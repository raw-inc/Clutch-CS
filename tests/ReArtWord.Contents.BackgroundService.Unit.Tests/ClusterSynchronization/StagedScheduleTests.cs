using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Recovery;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;
using Xunit;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization.StagedSynchronizationTests;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling.ScheduleRetentionTests;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;

/// <summary>履歴の取得を止めたまま、後から参加する Peer で実際のタイマーを起動します。</summary>
public sealed class StagedScheduleTests
{
    /// <summary>現役の受付位置と担当は先に確認でき、処理済みの入力本文だけが遅れて届いても新規の予定を受け付けます。</summary>
    /// <returns>同期前後で、未配送の回と新しい回が一件ずつ残ります。</returns>
    [Fact]
    public async Task NewTimerCanReserveWhileUnrelatedHistoryIsPendingAsync()
    {
        using MediaTestFiles firstFiles = new();
        using MediaTestFiles secondFiles = new();
        using RepositoryRuntime firstRuntime = await RepositoryFactory.CreateRuntimeAsync(firstFiles.Root, "host", new()).ConfigureAwait(true);
        using RepositoryRuntime secondRuntime = await RepositoryFactory.CreateRuntimeAsync(secondFiles.Root, "second", new()).ConfigureAwait(true);
        IDurableRepository firstStore = firstRuntime.Repository;
        IDurableRepository secondStore = secondRuntime.Repository;
        string clusterId = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        HistoryClock clock = new();
        await using PeerCluster first = Create(firstStore, firstFiles.Root, clusterId, "host", port, true, clock);
        await using PeerCluster second = Create(secondStore, secondFiles.Root, clusterId, "second", port, false, clock);
        using IDisposable clockLifetime = clock;
        await first.StartAsync().ConfigureAwait(true);
        SourcePcAssignment assigned = await SourcePcAssignmentRetentionTests.AssignAsync(firstStore, first, null).ConfigureAwait(true);
        ScheduleCursorStore original = new(first, firstStore);
        using ScheduledInputStore saved = original.Inputs;
        RemoteExecutionRequest source = Source(first);
        ScheduleCursor future = await original.ReadAsync(source, "future", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleCursor completed = await original.ReadAsync(source, "done", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot done = Input(source, completed.Key);
        completed = await original.AdvanceAsync(source, completed, done).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, completed.Outcome);
        Assert.NotNull(await saved.ChangeAsync(done.Id, false, item => item with { DispatchPermitted = true }).ConfigureAwait(true));
        Assert.NotNull(await saved.ChangeAsync(done.Id, false, item => item with { Outcome = EOutcome.Succeeded }).ConfigureAwait(true));
        ScheduleCursor current = await original.ReadAsync(source, "pending", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot pending = Input(source, current.Key);
        current = await original.AdvanceAsync(source, current, pending).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, current.Outcome);
        Guid unrelated = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await firstStore.ApplyBatchAsync(unrelated,
            [new("workflow:history-test", "state", null, NodeValue.FromObject(1))]).ConfigureAwait(true)).Outcome);

        // 既存の段階同期試験と同じ上限で参加を待ち、背景取得の再開は試験側で制御します。
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
        await second.StartAsync(timeout.Token).ConfigureAwait(true);
        while (!second.GetPeers().Any(peer => peer.InstanceId == second.LocalInstanceId && peer.Status == EPeerStatus.Ready)
            || !first.GetPeers().Any(peer => peer.InstanceId == second.LocalInstanceId && peer.Status == EPeerStatus.Ready))
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        RecoveryRepository incoming = RecoveryRepository.Create(secondStore)!;
        Assert.Equal(RecoveryRecordLedger.PendingReason, (await secondStore.ReadReceiptAsync(unrelated).ConfigureAwait(true))?.Reason);
        DurableEntry assignment = Assert.Single(await secondStore.ListAsync(SourcePcAssignments.ScopePrefix + "retention").ConfigureAwait(true));
        Assert.True(await new ReplicatedEntryConfirmation(second, secondStore).CheckAsync(assignment, assigned.OperationId, assigned.ConfirmedPeers, false).ConfigureAwait(true));
        ScheduleCursorStore schedules = new(second, secondStore);
        using ScheduledInputStore received = schedules.Inputs;
        RemoteExecutionRequest other = Source(second);
        Assert.Equal(future, await schedules.ReadAsync(other, "future", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Equal(current, await schedules.ReadAsync(other, "pending", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Equal(pending.Id, Assert.Single((await received.IndexAsync(false).ConfigureAwait(true)).Index.Entries).Id);
        Assert.Null((await received.ReadAsync(pending.Id, false).ConfigureAwait(true))!.Value.Record.Outcome);
        ScheduleCursor held = await schedules.ReadAsync(other, "done", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, held.Outcome);
        Assert.Equal("schedule.historyPending", held.Reason);

        NodeRegistry registry = new([new ScheduleNode()]);
        SourceSupervisor sources = new(registry, second, new WorkflowEngine(registry, second, second), new(second), schedules: schedules);
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        WorkflowDefinition definition = new("new-show", "New show", [
            new("timer", "scheduling.timer", JsonSerializer.SerializeToElement(new { mode = "once", at = DateTimeOffset.UnixEpoch, missed = "delay" }),
                Target: new(EExecutionScope.One, ["second"]), StartOnLoad: true),
        ], [], Enabled: true);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
        await sources.ApplyAsync(plan, timeout.Token).ConfigureAwait(true);
        while (!sources.GetSources().Any(item => item.Result is not null))
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        Assert.Equal(EOutcome.Succeeded, Assert.Single(sources.GetSources()).Result!.Outcome);
        Assert.True(0 < (await incoming.StatusAsync(timeout.Token).ConfigureAwait(true)).Pending);
        Assert.Equal(2, (await received.IndexAsync(false).ConfigureAwait(true)).Index.Entries.Count);
        clock.Resume();
        while (0 < (await incoming.StatusAsync(timeout.Token).ConfigureAwait(true)).Pending)
        {
            await Task.Delay(100, timeout.Token).ConfigureAwait(true);
        }
        await sources.ReconcileAsync(timeout.Token).ConfigureAwait(true);
        Assert.Equal(completed, await schedules.ReadAsync(other, "done", DateTimeOffset.UtcNow).ConfigureAwait(true));
        ScheduledInputIndex index = (await received.IndexAsync(false).ConfigureAwait(true)).Index;
        Assert.Equal(2, index.Entries.Count);
        Assert.Single(index.Entries, item => item.Id == pending.Id);
        Assert.DoesNotContain(index.Entries, item => item.Id == done.Id);
        Assert.Equal(EOutcome.Succeeded, (await secondStore.ReadReceiptAsync(unrelated).ConfigureAwait(true))?.Outcome);
    }

    /// <summary>旧版から索引の確認記録が後着する場合は、未受付の回だけを再判定し、手動停止を優先します。</summary>
    /// <returns>同期後の受付件数と、見送りを含む元の方針による判定です。</returns>
    [Theory]
    [InlineData("delay", false)]
    [InlineData("skip", false)]
    [InlineData("within", false)]
    [InlineData("delay", true)]
    public async Task DeferredIndexResumesUnlessStoppedAsync(string policy, bool stop)
    {
        using MediaTestFiles files = new();
        using MediaTestFiles origin = new();
        using RepositoryRuntime runtime = await RepositoryFactory.CreateRuntimeAsync(files.Root, "second", new()).ConfigureAwait(true);
        IDurableRepository store = runtime.Repository;
        using HistoryClock clock = new();
        await using PeerCluster peer = Create(store, files.Root, Guid.NewGuid().ToString("N"), "second", LargeSynchronizationTests.Port(), true, clock);
        await peer.StartAsync().ConfigureAwait(true);

        // 索引を先に取得し、索引を書き込んだ操作の本文だけが後から届く状態を作ります。
        SqliteRepository sender = new(Path.Combine(origin.Root, "state.db"));
        Guid operation = Guid.NewGuid();
        ScheduledInputIndex index = new(operation, peer.GetPeers(), []);
        DurableReceipt receipt = await sender.ApplyBatchAsync(operation,
            [new(ScheduledInputStore.IndexScope, ScheduledInputStore.IndexKey, null, NodeValue.FromObject(index))]).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, receipt.Outcome);
        string payload = JsonSerializer.Serialize(receipt);
        RecoveryRecord deferred = new(operation, receipt.Fingerprint, receipt.Outcome, receipt.Reason, SqlitePayload.Hash(payload), SourcePeer: "first");
        RepositorySnapshot snapshot = await sender.ExportAsync().ConfigureAwait(true);
        Assert.True(await store.ImportAsync(snapshot with { Receipts = [], DeferredHistory = [deferred], DeferredSourcePeer = "first" }).ConfigureAwait(true));
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        NodeRegistry registry = new([new ScheduleNode()]);
        SourceSupervisor sources = new(registry, peer, new WorkflowEngine(registry, peer, peer), new(peer), schedules: schedules);
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        WorkflowDefinition definition = new("show", "Show", [
            new("timer", "scheduling.timer", JsonSerializer.SerializeToElement(new { mode = "once", at = DateTimeOffset.UnixEpoch, missed = policy, toleranceMilliseconds = 1000 }),
                Target: new(EExecutionScope.One, ["second"]), StartOnLoad: true),
        ], [], Enabled: true);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
        await sources.ApplyAsync(plan, timeout.Token).ConfigureAwait(true);
        const string waiting = "schedule.historyPending";
        while (!sources.GetSources().Any(item => item.Status.ReasonCode is waiting))
        {
            Assert.DoesNotContain(sources.GetSources(), item => item.Result is not null);
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        if (stop)
        {
            Assert.Equal(EOutcome.Succeeded, (await sources.StopAsync("show", "timer", cancellationToken: timeout.Token).ConfigureAwait(true)).Outcome);
        }
        Assert.Equal(1, await RecoveryRepository.Create(store)!.FillAsync([new(deferred, payload)], timeout.Token).ConfigureAwait(true));
        while (!stop && !sources.GetSources().Any(item => item.Result is not null))
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        await sources.ReconcileAsync(timeout.Token).ConfigureAwait(true);
        ScheduledInputIndex received = (await inputs.IndexAsync(false).ConfigureAwait(true)).Index;
        if (stop)
        {
            Assert.Empty(received.Entries);
            return;
        }
        Guid id = Assert.Single(received.Entries).Id;
        ScheduledInputRecord record = (await inputs.ReadAsync(id, false).ConfigureAwait(true))!.Value.Record;
        Assert.Equal(DateTimeOffset.UnixEpoch, record.Input!.Schedule.ScheduledAt);
        Assert.Equal(policy, record.Input.Schedule.MissedPolicy.ToString(), ignoreCase: true);
        if (record.Input.Schedule.MissedPolicy == EScheduleMissedPolicy.Delay)
        {
            Assert.Equal(EOutcome.Succeeded, record.Input.Result.Outcome);
        }
        else
        {
            Assert.Equal("schedule.missed", record.Input.Result.ReasonCode);
        }
    }
}
