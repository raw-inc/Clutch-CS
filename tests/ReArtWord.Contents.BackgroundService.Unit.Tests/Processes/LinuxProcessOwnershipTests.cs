using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Processes;

/// <summary>旧記録、別の起動回、所有済みの子プロセスを区別します。</summary>
public sealed class LinuxProcessOwnershipTests
{
    /// <summary>同じ PID と時刻でも、旧記録から現在の起動回を推測して停止しません。</summary>
    /// <returns>旧記録の再読込と試験用プロセスの生存確認です。</returns>
    [LinuxFact]
    public async Task LegacyEvidenceDoesNotAuthorizeObservationOrStopAsync()
    {
        using ProcessTestScope scope = new();
        using Process child = new DefaultProcessPlatform().Start(scope.Definition);
        ProcessIdentity actual = ProcessIdentityReader.Capture(child);
        using TestProcessHandles owner = new();
        owner.Capture(actual);
        Assert.Equal(actual, Assert.Single(owner.Identities));
        ProcessIdentity old = actual with { LinuxStart = null };
        ProcessDefinition definition = scope.Definition with { ExistingProcess = old };
        using (ProcessService service = scope.CreateService())
        {
            Assert.Equal(EOutcome.Succeeded, await service.RegisterAsync(definition).ConfigureAwait(true));
        }
        using ProcessService reopened = scope.CreateService();
        ProcessOperationResult observed = await reopened.ObserveAsync(definition.Id).ConfigureAwait(true);
        Assert.Null(observed.Status!.Running);
        Assert.Equal("process.observationUnavailable", observed.Reason);
        Assert.Equal(EOutcome.Unknown, (await reopened.StopAsync(definition.Id, EProcessStopPolicy.Force, 1).ConfigureAwait(true)).Outcome);
        Assert.False(child.HasExited);
    }

    /// <summary>確認できない起動回を試験の回収対象に加えず、同じ起動回なら表示時刻の差を許容します。</summary>
    /// <returns>実際の子の終了確認です。</returns>
    [LinuxFact]
    public async Task CrashAndCleanupRequireKernelEvidenceAsync()
    {
        using ProcessTestScope scope = new();
        using Process child = new DefaultProcessPlatform().Start(scope.Definition);
        ProcessIdentity actual = ProcessIdentityReader.Capture(child);
        using TestProcessHandles owner = new();
        owner.Capture(actual);
        LinuxProcessStart start = Assert.IsType<LinuxProcessStart>(actual.LinuxStart);
        foreach (ProcessIdentity unverified in new[] { actual with { LinuxStart = null }, actual with { LinuxStart = start with { BootId = Guid.NewGuid() } },
            actual with { LinuxStart = start with { StartTicks = start.StartTicks + 1 } } })
        {
            using TestProcessHandles other = new();
            other.Capture(unverified);
            Assert.Empty(other.Identities);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessTestScope.CrashAsync(unverified)).ConfigureAwait(true);
            Assert.False(child.HasExited);
        }
        await ProcessTestScope.CrashAsync(actual with { StartedAt = actual.StartedAt.AddSeconds(-1) }).ConfigureAwait(true);
        Assert.True(child.HasExited);
    }

    /// <summary>起動直後に応答が失われても、起動記録の公開を待たずに所有済みの子を回収します。</summary>
    /// <returns>試験終了後の実プロセス確認です。</returns>
    [Fact]
    public async Task LostGroupLaunchIsOwnedBeforePublicationAsync()
    {
        Process observer;
        using (ApplicationGroupFixture fixture = new())
        {
            await fixture.RegisterAsync(false);
            fixture.UnknownStart = true;
            await fixture.Service.Groups.CommandAsync(new("show", EProcessGroupCommand.Start));
            await fixture.TickAsync();
            int pid = Assert.Single(fixture.Ids).Key;
            observer = Process.GetProcessById(pid);
            _ = observer.SafeHandle;
            Assert.False(observer.HasExited);
        }
        using (observer)
        {
            Assert.True(observer.HasExited);
        }
    }
}
