using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>独立したPeerへ並行配送しても、prepare/commit/abortの境界を崩しません。</summary>
public sealed class ParallelReplicationTests(ITestOutputHelper output)
{
    /// <summary>遅い準備も開始済みなら待ち、全準備成功後だけコミットし、拒否時は遅着予約も中止します。</summary>
    /// <returns>実UDPの並行準備、段階境界と後着予約の解放です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllStartedPreparationsFinishBeforeCommitOrAbort(bool reject)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        PausedRepository local = new(), left = new() { Reject = reject }, right = new();
        await using PeerCluster first = Create(local, cluster, "first", port, true);
        await using PeerCluster second = Create(left, cluster, "second", port, false);
        await using PeerCluster third = Create(right, cluster, "third", port, false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        PeerCluster[] peers = [first, second, third];

        // この試験では遅い準備を待つことを検証します。確認後に参加者を選び直すと、
        // 対象から外れた Peer にも準備開始の通知を求めることになります。
        PeerInfo[] members = await StartAsync(peers, timeout.Token);
        Guid operation = Guid.NewGuid();
        local.Operation = left.Operation = right.Operation = operation;
        local.LastPreparation = left.LastPreparation = right.LastPreparation = right.Finished.Task;
        local.Release.TrySetResult();
        Task<DurableReceipt> writing = first.ReplicateFixedAsync(operation, [new("configuration", "parallel", null, NodeValue.FromObject(42))], members, timeout.Token).AsTask();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable writingLifetime = new TestTaskLifetime(writing, timeout).ConfigureAwait(true);
        try
        {
            await TestCheckpoint.WaitAsync(Task.WhenAll(left.Entered.Task, right.Entered.Task), writing,
                result => $"両方の準備が始まる前に複製が終了しました。{result.Outcome} / {result.Reason}", timeout.Token);
            left.Release.TrySetResult();
            await TestCheckpoint.WaitAsync(left.Finished.Task, writing,
                result => $"second の準備が終わる前に複製が終了しました。{result.Outcome} / {result.Reason}", timeout.Token);
            Assert.False(writing.IsCompleted);
            Assert.Equal(0, local.Commits + left.Commits + right.Commits);
            Assert.Equal(0, local.Aborts + left.Aborts + right.Aborts);
            right.Release.TrySetResult();
            DurableReceipt result = await writing.WaitAsync(timeout.Token);
            Assert.True(right.Finished.Task.IsCompletedSuccessfully);
            Assert.False(local.DecidedEarly || left.DecidedEarly || right.DecidedEarly);
            if (reject)
            {
                Assert.Equal(EOutcome.Failed, result.Outcome);
                Assert.Equal("fixture.rejected", result.Reason);
                Assert.Equal(0, local.Commits + left.Commits + right.Commits);
                foreach (PausedRepository store in new[] { local, left, right })
                {
                    Assert.Null(await store.ReadPreparationAsync(operation, timeout.Token));
                    Assert.False(await store.HasPendingWriteAsync("configuration", "parallel", timeout.Token));
                    Assert.Null(await store.ReadAsync("configuration", "parallel", timeout.Token));
                }
            }
            else
            {
                Assert.Equal(EOutcome.Succeeded, result.Outcome);
                Assert.Equal(0, local.Aborts + left.Aborts + right.Aborts);
                foreach (PausedRepository store in new[] { local, left, right })
                {
                    Assert.Equal(1, store.Commits);
                    Assert.Equal(42, (await store.ReadAsync("configuration", "parallel", timeout.Token))!.Value!.Json.GetInt32());
                }
            }
        }
        finally
        {
            left.Release.TrySetResult();
            right.Release.TrySetResult();
            output.WriteLine($"操作 {operation:N} の準備開始: second={left.Entered.Task.IsCompleted}, third={right.Entered.Task.IsCompleted}");
            output.WriteLine(ReplicationParticipants.Describe(peers));
        }
    }

    /// <summary>参加者の確認後に自分が利用不能になった場合は、固定した相手にも準備を依頼しません。</summary>
    /// <returns>複製を開始できなかった理由と、相手の準備が未実行であることを確認します。</returns>
    [Fact]
    public async Task FixedParticipantsDoNotOverrideLocalReadinessAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        Guid operation = Guid.NewGuid();
        PausedRepository local = new(), remote = new() { Operation = operation };
        remote.Release.TrySetResult();
        await using PeerCluster first = Create(local, cluster, "first", port, true);
        await using PeerCluster second = Create(remote, cluster, "second", port, false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        PeerInfo[] members = await StartAsync([first, second], timeout.Token);
        first.ReadinessCheck = _ => ValueTask.FromResult(false);
        while (!first.GetPeers().Any(peer => peer.InstanceId == first.LocalInstanceId && peer.Status == EPeerStatus.Unavailable))
        {
            await Task.Delay(20, timeout.Token);
        }

        DurableReceipt result = await first.ReplicateFixedAsync(operation,
            [new("configuration", "unavailable", null, NodeValue.FromObject(42))], members, timeout.Token);
        Assert.Equal(EOutcome.NotExecuted, result.Outcome);
        Assert.Equal("Replication.LocalNotReady", result.Reason);
        Assert.False(remote.Entered.Task.IsCompleted);
        Assert.Null(await local.ReadAsync("cluster:replication-members", operation.ToString("N"), timeout.Token));
    }

    /// <summary>通常の複製では、事前に Ready だった相手でも、複製前に離脱した実体は待ちません。</summary>
    /// <returns>選ばれた相手の準備を待ち、その実体だけに確定したことを確認します。</returns>
    [Fact]
    public async Task DynamicReplicationWaitsOnlyForTheRemainingParticipantsAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        PausedRepository local = new(), left = new(), right = new();
        await using PeerCluster first = Create(local, cluster, "first", port, true);
        await using PeerCluster second = Create(left, cluster, "second", port, false);
        await using PeerCluster third = Create(right, cluster, "third", port, false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        PeerInfo[] initial = await StartAsync([first, second, third], timeout.Token);
        await second.DetachAsync(timeout.Token);
        while (!first.GetPeers().Any(peer => peer.InstanceId == second.LocalInstanceId && peer.Status == EPeerStatus.Detached))
        {
            await Task.Delay(20, timeout.Token);
        }

        _ = await ReplicationParticipants.WaitAsync([first, third], cancellationToken: timeout.Token);
        Guid operation = Guid.NewGuid();
        left.Operation = right.Operation = operation;
        Task<DurableReceipt> writing = first.ReplicateAsync(operation, [new("configuration", "dynamic", null, NodeValue.FromObject(42))], timeout.Token).AsTask();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable writingLifetime = new TestTaskLifetime(writing, timeout).ConfigureAwait(true);
        try
        {
            await TestCheckpoint.WaitAsync(right.Entered.Task, writing,
                result => $"third の準備開始前に複製が終了しました。{result.Outcome} / {result.Reason}", timeout.Token);
            Assert.False(left.Entered.Task.IsCompleted);
            Assert.False(writing.IsCompleted);
            DurableEntry? entry = await local.ReadAsync("cluster:replication-members", operation.ToString("N"), timeout.Token);
            PeerInfo[] selected = entry!.Value!.Json.Deserialize<PeerInfo[]>()!;
            Assert.Equal(initial.Where(peer => peer.InstanceId != second.LocalInstanceId).Select(peer => peer.InstanceId).Order(),
                selected.Select(peer => peer.InstanceId).Order());
        }
        finally
        {
            left.Release.TrySetResult();
            right.Release.TrySetResult();
            output.WriteLine($"操作 {operation:N} の準備開始: second={left.Entered.Task.IsCompleted}, third={right.Entered.Task.IsCompleted}");
            output.WriteLine(ReplicationParticipants.Describe([first, second, third]));
        }
        Assert.Equal(EOutcome.Succeeded, (await writing.WaitAsync(timeout.Token)).Outcome);
        Assert.False(left.Entered.Task.IsCompleted);
        Assert.Null(await left.ReadAsync("configuration", "dynamic", timeout.Token));
        Assert.Equal(42, (await right.ReadAsync("configuration", "dynamic", timeout.Token))!.Value!.Json.GetInt32());
    }

    /// <summary>全員の準備を待つ間に代表が変わるか、対象が復帰したら、合意前の退役を確定しません。</summary>
    /// <returns>準備を取り消し、担当の交代や復帰を以前の確認値で上書きしないことの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementRevalidatesAfterTheLastPrepareAsync(bool changeCoordinator)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        PausedRepository local = new(), other = new();
        PeerInfo missing = new("lost", Guid.NewGuid(), "lost", "127.0.0.1", port, EPeerStatus.Unavailable, 1, null, DateTimeOffset.MinValue);
        NodeValue known = NodeValue.FromObject(new { Format = 1, Peers = new[] { missing } });
        Assert.Equal(EOutcome.Succeeded, await local.WriteLocalSnapshotAsync("peer:first:membership", "known", known));
        await using PeerCluster owner = Create(local, cluster, "first", port, true);
        await using PeerCluster member = Create(other, cluster, "second", port, false);
        await using PeerCluster replacement = Create(new PausedRepository(), cluster, "lost", port, false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        _ = await StartAsync([owner, member], timeout.Token);
        PeerRetirementTarget target = new(cluster, missing.PeerId, missing.HostId, missing.InstanceId);
        PeerRetirementPreview plan;
        do
        {
            await Task.Delay(25, timeout.Token);
            plan = await owner.Retirements.PreviewAsync(target, timeout.Token);
        }
        while (plan.Confirmation is null || plan.Members.Count != 2);
        PeerRetirementRequest request = new(Guid.NewGuid(), target, plan.Confirmation);
        other.Operation = request.OperationId;
        Task<PeerRetirementResult> action = owner.Retirements.RetireAsync(request, timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = new TestTaskLifetime(action, timeout).ConfigureAwait(true);
        try
        {
            await TestCheckpoint.WaitAsync(other.Entered.Task, action,
                result => $"second の準備開始前に退役処理が終了しました。{result.Outcome} / {result.Reason}", timeout.Token);
            if (changeCoordinator)
            {
                await owner.DetachAsync(timeout.Token);
            }
            else
            {
                await replacement.StartAsync(timeout.Token);
                while (!member.GetPeers().Any(item => item.InstanceId == replacement.LocalInstanceId))
                {
                    if (action.IsCompleted)
                    {
                        PeerRetirementResult early = await action.ConfigureAwait(true);
                        Assert.Fail($"復帰を確認する前に退役処理が終了しました。{early.Outcome} / {early.Reason}");
                    }
                    await Task.Delay(25, timeout.Token);
                }
            }
        }
        finally
        {
            other.Release.TrySetResult();
            output.WriteLine($"退役操作 {request.OperationId:N} の準備開始: second={other.Entered.Task.IsCompleted}");
            output.WriteLine(ReplicationParticipants.Describe([owner, member]));
        }
        PeerRetirementResult result = await action.WaitAsync(timeout.Token);
        Assert.NotEqual(EOutcome.Succeeded, result.Outcome);
        Assert.False(owner.IsRetired(target.PeerId));
        Assert.False(member.IsRetired(target.PeerId));
        foreach (PausedRepository store in new[] { local, other })
        {
            Assert.Null(await store.ReadPreparationAsync(request.OperationId, timeout.Token));
            Assert.Empty(await store.ListAsync("membership.retired:" + cluster, timeout.Token));
        }
    }

    /// <summary>最初の Peer から順に起動し、全員が同じ参加者を確認するまで待ちます。</summary>
    /// <returns>最初の Peer が確認した参加者です。</returns>
    private static async Task<PeerInfo[]> StartAsync(PeerCluster[] peers, CancellationToken cancellationToken)
    {
        foreach (PeerCluster peer in peers)
        {
            await peer.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        return await ReplicationParticipants.WaitAsync(peers, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>参照専用照会も使用する通常の実通信Peerです。</summary>
    /// <returns>隔離した発見範囲のPeerです。</returns>
    private static PeerCluster Create(IDurableRepository repository, string cluster, string peer, int port, bool fresh) => new(
        new ClusterOptions(cluster, peer, peer, "127.0.0.1", "127.255.255.255", port, 1, fresh, Path.GetTempPath())
        { HeartbeatInterval = TimeSpan.FromMilliseconds(50), RequestTimeout = TimeSpan.FromSeconds(10) }, repository)
    { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>実際の保存規則を使い、指定操作の準備確認だけを止めます。</summary>
    private sealed class PausedRepository : DurableRepository
    {
        private readonly Lock gate = new();
        private readonly RepositoryDocument document = new();

        internal Guid Operation
        {
            get; set;
        }

        // 回数の確認直後に確定や中止が始まることもあるため、呼び出された時点で遅い Peer の準備が済んでいたかを記録します。
        internal Task LastPreparation
        {
            get; set;
        } = Task.CompletedTask;

        internal bool DecidedEarly
        {
            get; private set;
        }

        internal bool Reject
        {
            get; init;
        }

        internal int Commits
        {
            get; private set;
        }

        internal int Aborts
        {
            get; private set;
        }

        internal TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finished
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>一Peerの準備待ちで他Peerへの配送が止まらないことを確認します。</summary>
        /// <returns>通常準備または明示した拒否です。</returns>
        public override async ValueTask<DurableReceipt> PrepareAsync(Guid operationId, IReadOnlyList<DurableMutation> mutations, CancellationToken cancellationToken = default)
        {
            if (operationId != Operation)
            {
                return await base.PrepareAsync(operationId, mutations, cancellationToken).ConfigureAwait(false);
            }
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Reject)
            {
                Finished.TrySetResult();
                return new(operationId, string.Empty, EOutcome.Failed, [], "fixture.rejected");
            }
            DurableReceipt result = await base.PrepareAsync(operationId, mutations, cancellationToken).ConfigureAwait(false);
            Finished.TrySetResult();
            return result;
        }

        /// <summary>全準備が終わる前にコミットへ進んでいないことを数えます。</summary>
        /// <returns>元の保存結果です。</returns>
        public override ValueTask<DurableReceipt> CommitAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            if (operationId == Operation)
            {
                DecidedEarly |= !LastPreparation.IsCompleted;
                Commits++;
            }
            return base.CommitAsync(operationId, cancellationToken);
        }

        /// <summary>準備応答が遅いPeerも取り残さず中止します。</summary>
        /// <returns>予約解除結果です。</returns>
        public override ValueTask<DurableReceipt> AbortPreparedAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            if (operationId == Operation)
            {
                DecidedEarly |= !LastPreparation.IsCompleted;
                Aborts++;
            }
            return base.AbortPreparedAsync(operationId, cancellationToken);
        }

        /// <summary>一回の保存を試験文書上でも排他します。</summary>
        /// <returns>製品の保存規則による結果です。</returns>
        private protected override T Access<T>(Func<RepositoryDocument, T> operation, bool write)
        {
            using (gate.EnterScope())
            {
                return operation(document);
            }
        }
    }
}
