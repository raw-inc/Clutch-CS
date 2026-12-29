using System.Diagnostics;
using System.Globalization;
using ReArtWord.Contents.BackgroundService.Client.Operations.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>登録フォームと永続化を通した既存プロセスの識別を確認します。</summary>
public sealed class ApplicationIdentityTests
{
    /// <summary>表示名だけを変えて保存しても、再読込後に同じ起動回を監視します。</summary>
    /// <returns>実プロセスを参照する登録と監視の検証です。</returns>
    [Fact]
    public async Task ObserveOnlySaveKeepsTheRegisteredInstanceAsync()
    {
        using Process self = Process.GetCurrentProcess();
        ProcessIdentity identity = ProcessIdentityReader.Capture(self);
        ApplicationRegistrationDraft fresh = new(null)
        {
            Name = "Observer", Mode = EProcessMode.ObserveOnly, Executable = Environment.ProcessPath!, Directory = AppContext.BaseDirectory,
            Pid = identity.ProcessId.ToString(CultureInfo.InvariantCulture), StartedAt = identity.StartedAt.ToString("O", CultureInfo.InvariantCulture),
        };

        Assert.Null(fresh.Build().ExistingProcess!.LinuxStart);
        if (identity.LinuxStart is { } evidence)
        {
            fresh.LinuxBootId = evidence.BootId.ToString();
            Assert.Throws<InvalidOperationException>(() => fresh.Build());
            fresh.LinuxStartTicks = evidence.StartTicks.ToString(CultureInfo.InvariantCulture);
        }
        ProcessDefinition definition = fresh.Build();
        Assert.Equal(identity, definition.ExistingProcess);
        string root = Directory.CreateTempSubdirectory("observe-only-").FullName;
        try
        {
            SqliteRepository repository = new(Path.Combine(root, "state.db"));
            Guid instance;
            using (ProcessService service = new(repository, "local", new()))
            {
                Assert.Equal(EOutcome.Succeeded, await service.RegisterAsync(definition));
                ProcessStatus before = (await service.ObserveAsync(definition.Id)).Status!;
                Assert.True(before.Running);
                instance = before.InstanceId;
                RegisteredProcess current = Assert.Single(await service.ListAsync());
                ApplicationRegistrationDraft draft = new(current.Definition) { Name = "Renamed" };
                ProcessDefinition saved = ContractJson.Copy(draft.Build());
                Assert.Equal(identity, saved.ExistingProcess);
                Assert.Equal(EOutcome.Succeeded, await service.RegisterAsync(saved, current.Version));
            }
            using ProcessService reopened = new(repository, "local", new());
            ProcessStatus after = (await reopened.ObserveAsync(definition.Id)).Status!;
            Assert.Equal(instance, after.InstanceId);
            Assert.Equal(identity, after.Identity);
            Assert.True(after.Running);
            Assert.Equal("Renamed", Assert.Single(await reopened.ListAsync()).Definition.DisplayName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>同じ瞬間の別表記は保持し、PID または開始時刻の変更で保存済みの証拠を破棄します。</summary>
    [Fact]
    public void EditedOrNewTargetsNeverInheritLinuxEvidence()
    {
        ProcessIdentity identity = new(42, DateTimeOffset.UnixEpoch) { LinuxStart = new(Guid.NewGuid(), 123) };
        ProcessDefinition original = new("observer", EProcessMode.ObserveOnly, "/opt/player", [], "/opt", ExistingProcess: identity);
        ApplicationRegistrationDraft draft = new(original) { StartedAt = "1970-01-01T09:00:00+09:00" };
        Assert.Equal(identity, draft.Build().ExistingProcess);
        draft.Pid = "43";
        Assert.Null(draft.Build().ExistingProcess!.LinuxStart);
        draft.Pid = "42";
        draft.StartedAt = identity.StartedAt.AddTicks(1).ToString("O", CultureInfo.InvariantCulture);
        Assert.Null(draft.Build().ExistingProcess!.LinuxStart);
        ApplicationRegistrationDraft fresh = new(null)
        {
            Name = "New", Mode = EProcessMode.ObserveOnly, Executable = "/opt/player", Directory = "/opt",
            Pid = "42", StartedAt = "1970-01-01T00:00:00Z",
        };

        Assert.Null(fresh.Build().ExistingProcess!.LinuxStart);
        fresh.LinuxBootId = identity.LinuxStart.BootId.ToString();
        fresh.LinuxStartTicks = "123";
        Assert.Equal(identity, fresh.Build().ExistingProcess);
        fresh.Pid = "100";
        Assert.Null(fresh.Build().ExistingProcess!.LinuxStart);
    }
}
