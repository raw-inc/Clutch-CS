using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.DeviceManagement.PowerSchedules;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.DeviceManagement.Power.Scheduling;
using ReArtWord.Contents.BackgroundService.Infrastructure.Observability.Events;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>通信不能になった後の退役操作自体が、別の処理や外部出力を開始しないことを検証します。</summary>
public sealed class PeerRetirementSafetyTests
{
    /// <summary>一時停止だけでは既知 Peer として残し、明示退役でも過去の確認先や予定は変えません。</summary>
    /// <returns>対象の確認、通知の抑制、未確定記録の保持、WoL の送信防止です。</returns>
    [Fact]
    public async Task RetirementDoesNotFireEventsOrRewriteTheOriginalDecisionAsync()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", fresh: true);
        await fixture.StartAsync("b");
        PeerCluster owner = fixture.Peers["a"];
        await ManualSafetyFixture.WaitForPairAsync(owner, fixture.Peers["b"]);
        PeerInfo original = owner.GetPeers().Single(item => item.PeerId is "b");
        await fixture.StopAsync("b");
        await fixture.WaitForStatesAsync("a", [("b", EPeerStatus.Unavailable)]);
        IDurableRepository store = fixture.Repositories["a"];
        Guid past = Guid.NewGuid();
        string key = past.ToString("N");
        DurableReceipt pending = new(past, "original", EOutcome.Unknown, [], "Persistence.CommitConflict");
        HostPowerSchedule wake = new(Guid.NewGuid(), EHostPowerScheduleAction.Wake, "12:00");
        HostPowerScheduleRecord configuration = new(original.HostId, [wake], DateTimeOffset.UtcNow, Guid.NewGuid(), [original]);
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [
            new("cluster:operations", key, null, NodeValue.FromObject(pending)),
            new("cluster:replication-members", key, null, NodeValue.FromObject(new[] { original })),
            new("execution:schedules:cues", "next", null, NodeValue.FromObject(new { ConfirmedPeers = new[] { original } })),
            new("host:power-schedules", original.HostId, null, NodeValue.FromObject(configuration)),
            new("host:power-wake", original.HostId, null, NodeValue.FromObject(new { original.HostId })),
        ])).Outcome);
        owner.UpdateHostGroups(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["cues"] = [original.HostId] });
        WorkflowEventHub events = new(owner.LocalPeerId, owner.LocalInstanceId);
        PeerEventObservations observations = new(owner, events);
        await observations.RefreshAsync();
        long before = events.Statistics.Published;
        PeerRetirementTarget target = new(owner.LocalClusterId, original.PeerId, original.HostId, original.InstanceId);
        PeerRetirementPreview plan = await owner.Retirements.PreviewAsync(target);
        Assert.Contains(plan.Impacts, item => item.Kind is "PowerSchedule");
        Assert.Contains(plan.Impacts, item => item.Kind is "WakeOnLan");
        Assert.Contains(plan.Impacts, item => item.Kind is "Group");
        Assert.Contains(plan.Impacts, item => item.Kind is "Schedule");
        Assert.Contains(plan.Impacts, item => item.Kind is "Unknown" && string.Equals(item.Key, key, StringComparison.Ordinal));
        DurableEntry? members = await store.ReadAsync("cluster:replication-members", key);
        DurableEntry? schedule = await store.ReadAsync("execution:schedules:cues", "next");
        PeerRetirementRequest request = new(Guid.NewGuid(), target, Assert.IsType<string>(plan.Confirmation));
        Assert.Equal(EOutcome.Succeeded, (await owner.Retirements.RetireAsync(request)).Outcome);
        await observations.RefreshAsync();
        Assert.Equal(before, events.Statistics.Published);
        Assert.Equal(EOutcome.Unknown, (await owner.GetOperationAsync(past))?.Outcome);
        Assert.Equal(members?.Version, (await store.ReadAsync("cluster:replication-members", key))?.Version);
        Assert.Equal(schedule?.Version, (await store.ReadAsync("execution:schedules:cues", "next"))?.Version);
        Assert.Contains(original.HostId, owner.GetHostGroups()["cues"]);

        // 退役前にすでに送信権を取得していた予定も、配送直前に確認します。
        HostPowerScheduleOperations power = new(owner, store, TimeProvider.System);
        HostPowerScheduleOccurrence occurrence = new(wake.Id, DateTimeOffset.UtcNow, Guid.NewGuid(), EOutcome.Unknown, null);
        NodeResult result = await power.DispatchAsync(original.HostId, wake, occurrence, RequestAdmission.Start(TimeProvider.System, TimeSpan.FromMinutes(1)));
        Assert.Equal(EOutcome.NotExecuted, result.Outcome);
        Assert.Equal("powerSchedule.retired", result.ReasonCode);
    }

    /// <summary>離脱は後で再参加できる状態です。停止後に確認済みの実体と、新しい実体を区別します。</summary>
    /// <returns>復帰済みの対象と古いプレビューで退役できないことを確認します。</returns>
    [Fact]
    public async Task AReturningPeerInvalidatesTheReviewedInstanceAsync()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", fresh: true);
        await fixture.StartAsync("b");
        PeerCluster owner = fixture.Peers["a"];
        PeerCluster returning = fixture.Peers["b"];
        await ManualSafetyFixture.WaitForPairAsync(owner, returning);
        PeerRetirementTarget target = new(owner.LocalClusterId, "b", "b", returning.LocalInstanceId);
        await returning.DetachAsync();
        await fixture.WaitForStatesAsync("a", [("b", EPeerStatus.Detached)]);
        Assert.Null((await owner.Retirements.PreviewAsync(target)).Confirmation);
        await returning.RejoinAsync();
        await ManualSafetyFixture.WaitForPairAsync(owner, returning);
        await fixture.StopAsync("b");
        await fixture.WaitForStatesAsync("a", [("b", EPeerStatus.Unavailable)]);
        PeerRetirementPreview plan = await owner.Retirements.PreviewAsync(target);
        PeerRetirementRequest request = new(Guid.NewGuid(), target, Assert.IsType<string>(plan.Confirmation));
        await fixture.StartAsync("b");
        await ManualSafetyFixture.WaitForPairAsync(owner, fixture.Peers["b"]);
        Assert.Equal(EOutcome.NotExecuted, (await owner.Retirements.RetireAsync(request)).Outcome);
        Assert.False(owner.IsRetired("b"));
        Assert.Equal(EOutcome.NotExecuted, (await owner.Retirements.ReadAsync(request.OperationId)).Outcome);
    }
}
