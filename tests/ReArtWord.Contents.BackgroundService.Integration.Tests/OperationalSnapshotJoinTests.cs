using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>設定保存後の新規参加を実プロセスで比較します。</summary>
public sealed class OperationalSnapshotJoinTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>有効版の証拠が期限を過ぎても、未適用の設定を採用せずに参加できるかを確認します。</summary>
    /// <returns>実際の起動情報と適用版です。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(32)]
    public async Task JoiningCoreKeepsUsingActiveRevisionUntilExplicitActivationAsync(int days)
    {
        string id = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(id, "a", port, true, "host-a");
        CorePeer second = new(id, "b", port, false, "host-b");
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable a = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable b = second.ConfigureAwait(true);
        output.WriteLine($"cluster={id}");
        await first.StartAsync().ConfigureAwait(true);
        await ScheduleHandoffTests.ReadyAsync(first).ConfigureAwait(true);
        ClusterOperationalState old = await first.GetAsync<ClusterOperationalState>("configuration.read").ConfigureAwait(true);
        ClusterOperationalSaveResult saved = await first.PostAsync<ClusterOperationalSaveResult>("configuration.save",
            new ClusterOperationalSaveRequest(Guid.NewGuid(), old.Saved!.Settings with { LiveWorkflowUpdates = !old.Saved.Settings.LiveWorkflowUpdates },
                old.Saved.Revision, EActivationPolicy.Explicit)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Shared.Outcome);
        Assert.Equal(EOutcome.Succeeded, saved.Snapshot.Outcome);
        Assert.Equal(EOutcome.NotExecuted, saved.Activation.Outcome);
        IDurableRepository store = await RepositoryFactory.CreateAsync(Path.Combine(first.DirectoryPath, "state"), "a", new(EStorageBackend.Sqlite)).ConfigureAwait(true);
        using HistoryArchiveService service = new(store);
        DataRetentionSettings settings = new(7, null, new Dictionary<ERetentionCategory, RetentionWindow> { [ERetentionCategory.Snapshots] = new(7, 30) });
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (int day in new[] { 0, 9, 32 })
        {
            if (days < day)
            {
                break;
            }
            for (int pass = 0; pass < 10; pass++)
            {
                await service.MaintainAsync(new(), settings, now.AddDays(day)).ConfigureAwait(true);
            }
        }
        Assert.Equal(2, (await store.ListAsync("snapshots").ConfigureAwait(true)).Count);
        await second.StartAsync().ConfigureAwait(true);
        JsonElement health = default;
        try
        {
            await CorePeer.WaitAsync(async token =>
            {
                health = await second.GetAsync<JsonElement>("health", token).ConfigureAwait(false);
                return health.GetProperty("ready").GetBoolean();
            }).ConfigureAwait(true);
        }
        finally
        {
            output.WriteLine($"health={health}");
        }
        ClusterOperationalState result = await second.GetAsync<ClusterOperationalState>("configuration.read").ConfigureAwait(true);
        Assert.Equal(old.Effective!.Revision, result.Effective?.Revision);
        Assert.Equal(saved.Revision, result.Saved?.Revision);
        Assert.NotEqual(result.Effective?.Revision, result.Saved?.Revision);

        await second.StopAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        await ScheduleHandoffTests.ReadyAsync(second).ConfigureAwait(true);
        ClusterOperationalState reopened = await second.GetAsync<ClusterOperationalState>("configuration.read").ConfigureAwait(true);
        Assert.Equal(old.Effective.Revision, reopened.Effective?.Revision);
        Assert.Equal(saved.Revision, reopened.Saved?.Revision);
    }
}
