using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Scheduling;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;
using Xunit;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling.ScheduleRetentionTests;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling;

/// <summary>日時指定の現在位置と未完了入力を、過去の操作結果の保持期間から切り離します。</summary>
public sealed class ScheduleHistoryTests
{
    /// <summary>長期間発火しないタイマーと、最後の一件を処理済みの空索引を同じ保存先で確認します。</summary>
    /// <returns>再読み込み後も処理済みの回は進めず、別の予定を追加できることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyIndexAndExistingCursorsSurviveRetirementAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor future = await schedules.ReadAsync(source, "future", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleCursor initial = await schedules.ReadAsync(source, "once", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, initial.Key);
        ScheduleCursor advanced = await schedules.AdvanceAsync(source, initial, input).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, advanced.Outcome);
        Assert.NotNull(await inputs.ChangeAsync(input.Id, false, current => current with { DispatchPermitted = true }).ConfigureAwait(true));
        Assert.NotNull(await inputs.ChangeAsync(input.Id, false, current => current with { Outcome = EOutcome.Succeeded }).ConfigureAwait(true));
        Assert.Empty((await inputs.IndexAsync(false).ConfigureAwait(true)).Index.Entries);
        await MaintainAsync(store).ConfigureAwait(true);
        ScheduleCursorStore reopened = new(peer, Repository(files.Root, json));
        using ScheduledInputStore next = reopened.Inputs;
        Assert.Equal(future, await reopened.ReadAsync(source, "future", DateTimeOffset.UtcNow).ConfigureAwait(true));
        ScheduleCursor once = await reopened.ReadAsync(source, "once", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, once.Outcome);

        // 位置と入力は一度の予約で保存します。位置だけを残すために、終了した入力本文を残してはいけません。
        Assert.Equal(advanced.Version, once.Version);
        Guid reservation = Guid.Parse(advanced.Version!);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(reservation).ConfigureAwait(true))?.Reason);
        Assert.Null(await store.ReadAsync("cluster:operations", reservation.ToString("N")).ConfigureAwait(true));
        Assert.Equal(advanced.LastScheduledAt, once.LastScheduledAt);
        Assert.Equal(advanced.Count, once.Count);
        Assert.Equal(advanced.Anchor, once.Anchor);
        ScheduledInputIndex empty = (await next.IndexAsync(false).ConfigureAwait(true)).Index;
        Assert.Empty(empty.Entries);
        Assert.Equal(EOutcome.NotExecuted, (await reopened.AdvanceAsync(source, once, input).ConfigureAwait(true)).Outcome);
        RemoteExecutionRequest other = source with { Id = Guid.NewGuid(), WorkflowId = "new" };
        ScheduleCursor fresh = await reopened.ReadAsync(other, "new", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await reopened.AdvanceAsync(other, fresh, Input(other, fresh.Key)).ConfigureAwait(true)).Outcome);

        // 新しい予約で空の索引が置き換わった後は、完了した入力の確認記録を回収できます。
        await MaintainAsync(store).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(empty.ChangeId).ConfigureAwait(true))?.Reason);
        ScheduleStateException expired = await Assert.ThrowsAsync<ScheduleStateException>(() => next.ReadAsync(input.Id, false).AsTask()).ConfigureAwait(true);
        Assert.Equal("schedule.inputHistoryExpired", expired.Reason);
        Assert.Single((await next.IndexAsync(false).ConfigureAwait(true)).Index.Entries);
    }

    /// <summary>入力の寿命を元の予約・取消・配送許可と分けて延長したり、配送前に戻したりしません。</summary>
    /// <returns>保持期間後の未完了入力とその所有権の照合です。</returns>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    public async Task PendingInputKeepsItsDispatchAndCancellationStateAsync(bool json, bool permitted, bool cancelled, bool local = false)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        if (local)
        {
            await peer.DetachAsync().ConfigureAwait(true);
        }
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor initial = await schedules.ReadAsync(source, "timeline", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, initial.Key);
        ScheduleCursor advanced = await schedules.AdvanceAsync(source, initial, input).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, advanced.Outcome);
        Assert.NotNull(await inputs.ChangeAsync(input.Id, local, record => record with { DispatchPermitted = permitted, CancellationRequested = cancelled }).ConfigureAwait(true));
        await MaintainAsync(store).ConfigureAwait(true);
        ScheduledInputRecord restored = (await inputs.ReadAsync(input.Id, local).ConfigureAwait(true))!.Value.Record;
        Assert.Equal(ContractJson.Hash(input), ContractJson.Hash(restored.Input));
        Assert.Equal(permitted, restored.DispatchPermitted);
        Assert.Equal(cancelled, restored.CancellationRequested);
        Assert.Equal(peer.LocalInstanceId, restored.OwnerInstanceId);
        Assert.Null(restored.Outcome);
        Assert.Equal(input.Id, Assert.Single((await inputs.IndexAsync(local).ConfigureAwait(true)).Index.Entries).Id);
        if (local)
        {
            Assert.Empty((await inputs.IndexAsync(false).ConfigureAwait(true)).Index.Entries);
            Assert.Null(await inputs.ReadAsync(input.Id, false).ConfigureAwait(true));
        }
        Assert.Equal(advanced.Count, (await schedules.ReadAsync(source, "timeline", DateTimeOffset.UtcNow).ConfigureAwait(true)).Count);
    }

    /// <summary>旧版で履歴本文が期限削除された現在値を、元の入力や配送許可を変更せずに再確定します。</summary>
    /// <returns>退役した ID は再使用せず、元の回数・許容期限・管理実体が保たれることの確認です。</returns>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task ExpiredReservationIsReconfirmedWithoutReplayingAsync(bool json, bool permitted, bool cancelled)
    {
        using MediaTestFiles files = new();
        using MediaTestFiles restoredFiles = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor initial = await schedules.ReadAsync(source, "once", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, initial.Key);
        input = input with { Schedule = input.Schedule with { MissedPolicy = EScheduleMissedPolicy.Within } };
        ScheduleCursor advanced = await schedules.AdvanceAsync(source, initial, input).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, advanced.Outcome);
        ScheduledInputRecord old = Assert.IsType<ScheduledInputRecord>(await inputs.ChangeAsync(input.Id, false,
            current => current with { CancellationRequested = cancelled, DispatchPermitted = permitted }).ConfigureAwait(true));
        IDurableRepository restored = Repository(restoredFiles.Root, json);
        PeerCluster restarted = CreatePeer(restored, restoredFiles.Root);
        await using ConfiguredAsyncDisposable restartLifetime = restarted.ConfigureAwait(true);
        await restarted.StartAsync().ConfigureAwait(true);
        await ImportExpiredAsync(store, restored).ConfigureAwait(true);
        ScheduleCursorStore current = new(restarted, restored);
        WorkflowFixture fixture = new();
        await using ConfiguredAsyncDisposable fixtureLifetime = fixture.ConfigureAwait(true);
        ScheduledInputStore renewed = current.Inputs;
        using ScheduledInputCoordinator coordinator = new(restarted, renewed, fixture.Compiler, fixture.Engine, fixture.Sources);
        RemoteExecutionRequest next = Source(restarted);
        string scope = ScheduleCursorStore.ScopePrefix + next.WorkflowId;
        Guid preparation = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await restored.PrepareAsync(preparation, [new(scope, initial.Key, advanced.Version, null)]).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Unknown, (await current.ReadAsync(next, "once", DateTimeOffset.UtcNow).ConfigureAwait(true)).Outcome);
        Assert.Equal(advanced.Version, (await restored.ReadAsync(scope, initial.Key).ConfigureAwait(true))?.Version);
        _ = await restored.AbortPreparedAsync(preparation).ConfigureAwait(true);
        ScheduleCursor cursor = await current.ReadAsync(next, "once", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.NotEqual(advanced.Version, cursor.Version);
        Assert.Equal(advanced with { Version = cursor.Version }, cursor);
        Assert.Equal(EOutcome.NotExecuted, (await current.AdvanceAsync(next, cursor, input).ConfigureAwait(true)).Outcome);
        ScheduledInputIndex index = (await renewed.IndexAsync(false).ConfigureAwait(true)).Index;
        ScheduledInputRecord record = (await renewed.ReadAsync(input.Id, false).ConfigureAwait(true))!.Value.Record;
        Assert.NotEqual(old.ChangeId, record.ChangeId);
        Assert.True(Assert.Single(index.Entries).Matches(record));
        Assert.Equal(ContractJson.Hash(old with { ChangeId = record.ChangeId, ConfirmedPeers = record.ConfirmedPeers }), ContractJson.Hash(record));
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await restored.ReadReceiptAsync(old.ChangeId).ConfigureAwait(true))?.Reason);
        Assert.Equal(cursor, await current.ReadAsync(next, "once", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Equal(record.ChangeId, (await renewed.ReadAsync(input.Id, false).ConfigureAwait(true))?.Record.ChangeId);
        Assert.Equal(index.ChangeId, (await renewed.IndexAsync(false).ConfigureAwait(true)).Index.ChangeId);
        if (permitted || cancelled)
        {
            await coordinator.RefreshAsync().ConfigureAwait(true);
            ScheduledInputRecord finished = (await renewed.ReadAsync(input.Id, false).ConfigureAwait(true))!.Value.Record;
            EOutcome expected = permitted ? EOutcome.Unknown
                                          : EOutcome.Cancelled;
            Assert.Equal(expected, finished.Outcome);
            Assert.Null(finished.Input);
            Assert.Empty((await renewed.IndexAsync(false).ConfigureAwait(true)).Index.Entries);
            Assert.Empty(fixture.Engine.Active());
        }
    }

    /// <summary>複数の Peer で保存した記録は、再起動した一台だけで古い版を採用しません。</summary>
    /// <returns>予定位置と空索引の両方が元の版のままであることの確認です。</returns>
    [Fact]
    public async Task RecoveryWaitsForPreviousParticipantsBeforeChangingAnyVersionAsync()
    {
        using MediaTestFiles files = new();
        using MediaTestFiles old = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursorStore schedules = new(peer, store);
        WorkflowFixture fixture = new();
        await using ConfiguredAsyncDisposable fixtureLifetime = fixture.ConfigureAwait(true);
        using ScheduledInputCoordinator coordinator = new(peer, schedules.Inputs, fixture.Compiler, fixture.Engine, fixture.Sources);
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor cursor = await schedules.ReadAsync(source, "timeline", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        PeerInfo first = Assert.Single(peer.GetPeers());
        PeerInfo[] members = [first, first with { PeerId = "other", HostId = "other", InstanceId = Guid.NewGuid() }];
        Guid original = Guid.NewGuid();
        string scope = ScheduleCursorStore.ScopePrefix + source.WorkflowId;
        IDurableRepository existing = Repository(old.Root, false);
        Assert.True(await existing.ImportAsync(await store.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        ScheduleProgressRecord progress = new(source.Node.Id, cursor with { Version = null }, original, members);
        ScheduledInputIndex empty = new(original, members, []);
        Assert.Equal(EOutcome.Succeeded, (await existing.ApplyBatchAsync(original,
            [new(scope, cursor.Key, cursor.Version, NodeValue.FromObject(progress)),
             new(ScheduledInputStore.IndexScope, ScheduledInputStore.IndexKey, null, NodeValue.FromObject(empty))]).ConfigureAwait(true)).Outcome);
        await ImportExpiredAsync(existing, store).ConfigureAwait(true);
        ScheduleCursor waiting = await schedules.ReadAsync(source, "timeline", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, waiting.Outcome);
        Assert.Equal("schedule.confirmationPeersUnavailable", waiting.Reason);
        ScheduleCursor fresh = await schedules.ReadAsync(source, "new", DateTimeOffset.UtcNow).ConfigureAwait(true);
        ScheduleCursor refused = await schedules.AdvanceAsync(source, fresh, Input(source, fresh.Key)).ConfigureAwait(true);
        Assert.Equal(waiting.Reason, refused.Reason);
        Assert.Equal(waiting.Outcome, refused.Outcome);
        Assert.Equal(original.ToString("N"), (await store.ReadAsync(scope, cursor.Key).ConfigureAwait(true))?.Version);
        Assert.Equal(original.ToString("N"), (await store.ReadAsync(ScheduledInputStore.IndexScope, ScheduledInputStore.IndexKey).ConfigureAwait(true))?.Version);
        await coordinator.RefreshAsync().ConfigureAwait(true);
        Assert.Equal(waiting.Reason, coordinator.LastProblem);

        // 参加待ちの間に別の Peer で確定した索引が届けば、古い待機理由を残しません。
        Guid change = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await existing.ApplyBatchAsync(change, [new(ScheduledInputStore.IndexScope,
            ScheduledInputStore.IndexKey, original.ToString("N"), NodeValue.FromObject(empty with { ChangeId = change }))]).ConfigureAwait(true)).Outcome);
        Assert.True(await store.ImportAsync(await existing.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        await coordinator.RefreshAsync().ConfigureAwait(true);
        Assert.Null(coordinator.LastProblem);
    }

    /// <summary>空索引に見えても保存の証拠がない場合は、正常な初回登録として上書きしません。</summary>
    /// <returns>予約失敗の理由と、未登録の回や受付済み位置が増えていないことの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrConflictedIndexDoesNotAdvanceTheTimerAsync(bool conflict)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor cursor = await schedules.ReadAsync(source, "timeline", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, cursor.Key);
        string reason = "schedule.indexUnconfirmed";
        await SaveUnconfirmedIndexAsync(store, peer).ConfigureAwait(true);
        if (conflict)
        {
            SqliteRepository branch = new(Path.Combine(files.Root, "branch.db"));
            await SaveUnconfirmedIndexAsync(branch, peer).ConfigureAwait(true);
            Assert.False(await store.ImportAsync(await branch.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
            reason = "schedule.indexConflict";
        }
        ScheduleCursor failed = await schedules.AdvanceAsync(source, cursor, input).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, failed.Outcome);
        Assert.Equal(reason, failed.Reason);
        Assert.Equal(cursor, await schedules.ReadAsync(source, "timeline", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Null(await inputs.ReadAsync(input.Id, false).ConfigureAwait(true));
        Assert.False(await schedules.CancelAsync(source).ConfigureAwait(true));
    }

    /// <summary>実在する入力の確認失敗と未登録を、照会・引き継ぎ・取消のすべてで区別します。</summary>
    /// <returns>結果不明の一件を再開せず、取消成功も返さないことの確認です。</returns>
    [Fact]
    public async Task UnconfirmedInputIsNotReportedAsMissingAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursorStore schedules = new(peer, store);
        WorkflowFixture fixture = new();
        await using ConfiguredAsyncDisposable fixtureLifetime = fixture.ConfigureAwait(true);
        using ScheduledInputCoordinator coordinator = new(peer, schedules.Inputs, fixture.Compiler, fixture.Engine, fixture.Sources);
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor initial = await schedules.ReadAsync(source, "timeline", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, initial.Key);
        Assert.Equal(EOutcome.Succeeded, (await schedules.AdvanceAsync(source, initial, input).ConfigureAwait(true)).Outcome);
        (ScheduledInputRecord record, DurableEntry entry) = (await schedules.Inputs.ReadAsync(input.Id, false).ConfigureAwait(true))!.Value;
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new(entry.Scope, entry.Key, entry.Version,
            NodeValue.FromObject(record with { ChangeId = Guid.NewGuid() }))]).ConfigureAwait(true)).Outcome);
        Assert.Null(await coordinator.ReadAsync(Guid.NewGuid()).ConfigureAwait(true));
        WorkflowRunStatus status = Assert.IsType<WorkflowRunStatus>(await coordinator.ReadAsync(input.Id).ConfigureAwait(true));
        Assert.Equal(EOutcome.Unknown, status.Outcome);
        Assert.Equal("schedule.inputUnconfirmed", status.Reason);
        Assert.False(await schedules.CancelAsync(source).ConfigureAwait(true));
        await coordinator.RefreshAsync().ConfigureAwait(true);
        Assert.Equal("schedule.inputUnconfirmed", coordinator.LastProblem);
        Assert.Empty(fixture.Engine.Active());
    }

    /// <summary>保存した現在値だけを、履歴本文が退役した状態で別の保存先に取り込みます。</summary>
    /// <returns>旧形式の削除済み履歴を含む復元です。</returns>
    private static async Task ImportExpiredAsync(IDurableRepository store, IDurableRepository restored)
    {
        RepositorySnapshot snapshot = await store.ExportAsync().ConfigureAwait(true);
        RetiredIdRange[] retired = snapshot.Receipts.Where(receipt => receipt.Outcome == EOutcome.Succeeded && receipt.Entries.Count != 0)
            .Select(receipt => RetiredIdRange.Operation(receipt.OperationId, true)).ToArray();
        Assert.True(await restored.ImportAsync(snapshot with { Receipts = [], RetiredRanges = retired }).ConfigureAwait(true));
    }

    /// <summary>索引の本文から参照する確認結果だけがない状態を作ります。</summary>
    /// <returns>空の索引を書き込んだ結果です。</returns>
    private static async Task SaveUnconfirmedIndexAsync(IDurableRepository store, PeerCluster peer)
    {
        ScheduledInputIndex index = new(Guid.NewGuid(), peer.GetPeers(), []);
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(),
            [new(ScheduledInputStore.IndexScope, ScheduledInputStore.IndexKey, null, NodeValue.FromObject(index))]).ConfigureAwait(true)).Outcome);
    }

    /// <summary>同じファイルから再開できる試験用リポジトリです。</summary>
    /// <returns>選択した保存先です。</returns>
    internal static IDurableRepository Repository(string root, bool json)
    {
        if (json)
        {
            return new JsonFileRepository(Path.Combine(root, "state.json"));
        }
        return new SqliteRepository(Path.Combine(root, "state.db"));
    }

    /// <summary>一つの試験専用クラスターをループバックに作ります。</summary>
    /// <returns>試験用の Peer です。</returns>
    internal static PeerCluster CreatePeer(IDurableRepository store, string root) => new(
        new ClusterOptions(Guid.NewGuid().ToString("N"), "local", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>OS の時計は変更せず、圧縮と期限削除の判定日時を進めます。</summary>
    /// <returns>各時点で保守処理を進めた結果です。</returns>
    internal static async Task MaintainAsync(IDurableRepository store, int throughDay = 32)
    {
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        foreach (int days in new[] { 0, 9, 32 })
        {
            if (throughDay < days)
            {
                break;
            }
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, start.AddDays(days)).ConfigureAwait(true);
            }
        }
    }
}
