using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Observability;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Observability.Events;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Observability;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Control;

/// <summary>事象をまとめても、発生元・重複・件数の既存境界を維持します。</summary>
public sealed class WorkflowEventBatchTests
{
    /// <summary>一括の内部事象を実UDPで受け、偽の発生元と重複事象を後続へ流しません。</summary>
    /// <returns>個別通知との互換性を含む内容確認です。</returns>
    [Fact]
    public async Task BatchedEventsKeepOriginChecksDeduplicationAndLegacyMessages()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        await using PeerCluster first = Create(cluster, "first", port, true);
        await using PeerCluster second = Create(cluster, "second", port, false);
        WorkflowEventHub firstHub = new(first.LocalPeerId, first.LocalInstanceId);
        WorkflowEventHub secondHub = new(second.LocalPeerId, second.LocalInstanceId);
        _ = new WorkflowEventExchange(first, firstHub);
        _ = new WorkflowEventExchange(second, secondHub);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await first.StartAsync(timeout.Token);
        await second.StartAsync(timeout.Token);
        while (first.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, timeout.Token);
        }
        IAsyncEnumerator<WorkflowEvent> reader = secondHub.SubscribeAsync(timeout.Token).GetAsyncEnumerator();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = reader.ConfigureAwait(true);
        Task<bool> waiting = reader.MoveNextAsync().AsTask();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable waitingLifetime = new TestTaskLifetime(waiting, timeout).ConfigureAwait(true);
        WorkflowEvent begin = new(Guid.NewGuid(), "test", DateTimeOffset.UtcNow, "first", NodeValue.FromObject(1), PeerInstanceId: first.LocalInstanceId);
        WorkflowEvent end = begin with { Id = Guid.NewGuid(), Data = NodeValue.FromObject(2) };
        WorkflowEvent wrong = begin with { Id = Guid.NewGuid(), PeerId = "unrelated" };
        NodeValue batch = NodeValue.FromObject(new[] { begin, wrong, end });
        await first.PublishTransientAsync("workflow.events.batch", batch, timeout.Token);
        Assert.True(await waiting.ConfigureAwait(true));
        Assert.Equal(begin.Id, reader.Current.Id);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(end.Id, reader.Current.Id);
        Assert.True(0 < secondHub.Statistics.DroppedDeliveries);
        await first.PublishTransientAsync("workflow.events.batch", batch, timeout.Token);
        await first.PublishTransientAsync("workflow.events.batch", NodeValue.FromObject(Enumerable.Repeat(end, 33)), timeout.Token);
        WorkflowEvent legacy = begin with { Id = Guid.NewGuid(), Data = NodeValue.FromObject(3) };
        await first.PublishTransientAsync("workflow.events", NodeValue.FromObject(legacy), timeout.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(legacy.Id, reader.Current.Id);
        Assert.Equal(3, secondHub.Statistics.Published);
    }

    /// <summary>購読なしからの最初の一件を含め、送信側・受信側の購読を別々に切り替えます。</summary>
    /// <returns>通知生成、転送、実際の受取り、購読解除後の統計です。</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfirmedIdlePeersResumeBeforeListeningAsync(bool local, bool remote)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        await using PeerCluster first = Create(cluster, "first", port, true);
        await using PeerCluster second = Create(cluster, "second", port, false);
        WorkflowEventHub sender = new(first.LocalPeerId, first.LocalInstanceId), receiver = new(second.LocalPeerId, second.LocalInstanceId);
        WorkflowEventExchange left = new(first, sender), right = new(second, receiver);
        using CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
        CancellationToken token = lifetime.Token;
        await first.StartAsync(token);
        await second.StartAsync(token);
        await ReadyAsync(first, second, token);
        Task running = Task.WhenAll(left.RunAsync(token), right.RunAsync(token));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable forwarding = new TestTaskLifetime(running, lifetime).ConfigureAwait(true);
        await QuietAsync(sender, token);
        int created = 0, forwarded = 0, echoed = 0;
        sender.LocalPublished += (_, _) => Interlocked.Increment(ref forwarded);
        receiver.LocalPublished += (_, _) => Interlocked.Increment(ref echoed);
        WorkflowEvent CreateEvent()
        {
            created++;
            return new(Guid.NewGuid(), "test", DateTimeOffset.UtcNow, "first", NodeValue.FromObject(new string('x', 65536)));
        }
        await WorkflowEventBoundary.PublishAsync(sender, CreateEvent, token);
        Assert.Equal(0, created);
        Assert.Equal(1, sender.Statistics.Suppressed);
        Assert.Equal(0, sender.Statistics.OmittedValues);
        Assert.Equal(0, sender.Statistics.DroppedDeliveries);
        using (CancellationTokenSource reads = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            IAsyncEnumerator<WorkflowEvent> here = sender.SubscribeAsync(reads.Token).GetAsyncEnumerator();
            IAsyncEnumerator<WorkflowEvent> there = receiver.SubscribeAsync(reads.Token).GetAsyncEnumerator();
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable hereLifetime = here.ConfigureAwait(true);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable thereLifetime = there.ConfigureAwait(true);
            Task<bool> a = local ? here.MoveNextAsync().AsTask()
                                 : Task.FromResult(false);
            Task<bool> b = remote ? there.MoveNextAsync().AsTask()
                                  : Task.FromResult(false);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable readLifetime = new TestTaskLifetime(Task.WhenAll(a, b), reads).ConfigureAwait(true);
            if (local)
            {
                await sender.ConfirmSubscriptionAsync(token);
            }
            if (remote)
            {
                await receiver.ConfirmSubscriptionAsync(token);
            }
            await WorkflowEventBoundary.PublishAsync(sender, CreateEvent, token);
            Assert.Equal(local, await a.ConfigureAwait(true));
            Assert.Equal(remote, await b.ConfigureAwait(true));
            Assert.Equal(1, created);
            Assert.Equal(1, sender.Statistics.OmittedValues);
            Assert.Equal(1, sender.Statistics.Published);
            Assert.Equal(remote ? 1
                                : 0, forwarded);
            Assert.Equal(0, echoed);
            if (remote)
            {
                Assert.Equal("event.dataOmitted", there.Current.DetailReason);
                Assert.Equal(first.LocalInstanceId, there.Current.PeerInstanceId);
            }
            if (local && remote)
            {
                Assert.Equal(here.Current.Id, there.Current.Id);
            }
        }
        await QuietAsync(sender, token);
        await WorkflowEventBoundary.PublishAsync(sender, CreateEvent, token);
        Assert.Equal(1, created);
        Assert.Equal(2, sender.Statistics.Suppressed);
        Assert.Equal(0, sender.Statistics.DroppedDeliveries);
    }

    /// <summary>購読照会に対応しない実体が参加したら、以前の「購読なし」を破棄します。</summary>
    /// <returns>更新前の Peer にも従来形式で最初の一件が届くことの確認です。</returns>
    [Fact]
    public async Task NewLegacyInstanceInvalidatesAnIdleClusterAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        await using PeerCluster first = Create(cluster, "first", port, true);
        WorkflowEventHub sender = new(first.LocalPeerId, first.LocalInstanceId);
        WorkflowEventExchange exchange = new(first, sender);
        using CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
        CancellationToken token = lifetime.Token;
        await first.StartAsync(token);
        Task running = exchange.RunAsync(token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable forwarding = new TestTaskLifetime(running, lifetime).ConfigureAwait(true);
        await QuietAsync(sender, token);
        await using PeerCluster legacy = Create(cluster, "second", port, false);
        TaskCompletionSource<Guid> arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        legacy.RegisterTransientHandler("workflow.events", (_, _, value, _) =>
        {
            arrived.TrySetResult(value.Json.GetProperty(nameof(WorkflowEvent.Id)).GetGuid());
            return Task.CompletedTask;
        });

        await legacy.StartAsync(token);
        await ReadyAsync(first, legacy, token);
        Guid id = Guid.NewGuid();
        await sender.PublishAsync(new(id, "test", DateTimeOffset.UtcNow, "first", NodeValue.FromObject(1)), token);
        Assert.Equal(id, await arrived.Task.WaitAsync(token));
        Assert.Equal(0, sender.Statistics.Suppressed);
    }

    /// <summary>購読開始を確認した後に以前の回答が届いても、転送を再び止めません。</summary>
    /// <returns>時刻や実行速度に依存せず、旧回答と送信再開の順序を制御した試験です。</returns>
    [Fact]
    public async Task DelayedNegativeReplyCannotUndoResumeAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        await using PeerCluster first = Create(cluster, "first", port, true);
        await using PeerCluster second = Create(cluster, "second", port, false);
        WorkflowEventHub sender = new(first.LocalPeerId, first.LocalInstanceId);
        WorkflowEventDemand demand = new(first, sender);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
        CancellationToken token = lifetime.Token;
        second.RegisterInspection(WorkflowEventDemand.Query, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            return new(EOutcome.Succeeded, NodeValue.FromObject(false));
        });

        await first.StartAsync(token);
        await second.StartAsync(token);
        await ReadyAsync(first, second, token);
        Task pending = demand.RefreshAsync(token);
        try
        {
            await entered.Task.WaitAsync(token).ConfigureAwait(true);
            ClusterRequest resume = ClusterRequest.Start(WorkflowEventDemand.Resume, first.LocalPeerId, first.LocalInstanceId,
                TimeSpan.FromSeconds(10), NodeValue.FromObject(second.LocalInstanceId));
            ClusterResponse response = await second.InspectAsync(resume, token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, response.Outcome);
        }
        finally
        {
            release.TrySetResult();
            await pending.ConfigureAwait(true);
        }
        Assert.True(demand.NeedsRemote);
        await demand.RefreshAsync(token).ConfigureAwait(true);
        Assert.False(demand.NeedsRemote);
    }

    /// <summary>同じ二つの起動実体が実際に参加するまで進めません。</summary>
    /// <returns>固定の待ち時間ではなく参加情報で確認します。</returns>
    private static async Task ReadyAsync(PeerCluster first, PeerCluster second, CancellationToken cancellationToken = default)
    {
        while (!first.GetPeers().Any(peer => peer.InstanceId == second.LocalInstanceId && peer.Status == EPeerStatus.Ready)
            || !second.GetPeers().Any(peer => peer.InstanceId == first.LocalInstanceId && peer.Status == EPeerStatus.Ready))
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>現在の参加者が購読していないことを相互確認してから試験を始めます。</summary>
    /// <returns>送信の省略が許可された状態です。</returns>
    private static async Task QuietAsync(WorkflowEventHub sender, CancellationToken cancellationToken = default)
    {
        while (sender.Demand!.NeedsRemote)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>独立した通常Peerを作ります。</summary>
    /// <returns>実発見・同期を使用する試験Peerです。</returns>
    private static PeerCluster Create(string cluster, string peer, int port, bool fresh) => new(
        new ClusterOptions(cluster, peer, peer, "127.0.0.1", "127.255.255.255", port, 1, fresh, Path.GetTempPath())
        { HeartbeatInterval = TimeSpan.FromMilliseconds(50) }, new MemoryRepository())
    { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>既存の保存規則を使う試験の状態です。</summary>
    private sealed class MemoryRepository : DurableRepository
    {
        private readonly RepositoryDocument document = new();
        private readonly Lock gate = new();

        /// <summary>一つの保存操作を排他します。</summary>
        /// <returns>その保存操作の結果です。</returns>
        private protected override T Access<T>(Func<RepositoryDocument, T> operation, bool write)
        {
            using (gate.EnterScope())
            {
                return operation(document);
            }
        }
    }
}
