using System.Net;
using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>通信待ち期限と開始済み処理の寿命を分けます。</summary>
public sealed class RemoteNodeCompletionTests : IDisposable
{
    private readonly MediaTestFiles files = new();

    /// <summary>永続記録と通信受付のIDを分けても、結果照会と保存方式を変えた再送は元の一回を参照します。</summary>
    /// <returns>旧要求の互換読取りと、新要求の実通信・保存結果です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeIdentityAndDeliveryIdentityKeepOneExecutionAsync(bool legacy)
    {
        int port = Port();
        string cluster = Guid.NewGuid().ToString("N");
        SqliteRepository source = Repository(), target = Repository();
        await using PeerCluster first = Peer(source, cluster, "first", port, true);
        await using PeerCluster second = Peer(target, cluster, "second", port, false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await first.StartAsync(timeout.Token);
        await second.StartAsync(timeout.Token);
        await WaitForParticipationAsync(first, second, timeout.Token);
        RequestAdmission admission = RequestAdmission.Start(TimeProvider.System, TimeSpan.FromMinutes(5));
        Guid id = legacy ? Guid.CreateVersion7(admission.SourceNow)
                         : OperationIdentity.CreateDurableRequest();
        Guid receipt = legacy ? Guid.Empty
                              : Guid.CreateVersion7(admission.SourceNow);
        RemoteExecutionRequest request = new(id, Guid.NewGuid(), "fixture", "revision", new("node", "test", NodeSettings.Schema("{}")),
            new Dictionary<string, NodeValue>(), "second", second.LocalInstanceId, admission.ExpiresAt, BufferedReceipt: true, ReceiptId: receipt) { Admission = admission };
        if (!legacy)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            HistoryRetentionBoundary boundary = new(new Dictionary<ERetentionCategory, DateTimeOffset>(), new Dictionary<ERetentionCategory, DateTimeOffset>(), now.AddDays(1), now.AddDays(31));
            await target.WriteLocalSnapshotAsync(RepositoryHistoryGuard.Scope, "boundary", NodeValue.FromObject(boundary), timeout.Token);
        }
        int effects = 0;
        second.RemoteExecutionHandler = async (received, token) =>
        {
            Interlocked.Increment(ref effects);
            Assert.Equal(request.Id, received.Id);
            Assert.Equal(request.DeliveryId, received.DeliveryId);
            DurableMutation mutation = new("peer:second:file-recovery", received.Id.ToString("N"), null,
                NodeValue.FromObject(new { CompletedAt = DateTimeOffset.UtcNow }));
            Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(OperationIdentity.Create(shared: false), [mutation], token).ConfigureAwait(false)).Outcome);
            return NodeResult.Success(NodeValue.FromObject(42));
        };

        Assert.Equal(EOutcome.Succeeded, (await first.ExecuteAsync(request, timeout.Token)).Outcome);
        ClusterRequest query = new(request.DeliveryId, "node.execute", request.TargetPeerId, request.TargetInstanceId, request.ExpiresAt, NodeValue.FromObject(request));
        Assert.Equal(EOutcome.Succeeded, (await first.QueryRequestAsync(query, timeout.Token)).Response?.Outcome);
        Assert.Equal(EOutcome.Failed, (await first.ExecuteAsync(request with { BufferedReceipt = false }, timeout.Token)).Outcome);
        Assert.NotNull(await target.ReadAsync("peer:second:file-recovery", request.Id.ToString("N"), timeout.Token));
        Assert.Equal(1, effects);
    }

    /// <summary>初回の準備確認に失敗しても、要求送信前の復旧待ちでは試験時計を止めません。</summary>
    /// <returns>二台が実通信で参加を完了する確認です。</returns>
    [Fact]
    public async Task RequestClockAllowsInitialParticipationToRecoverAsync()
    {
        RequestTestClock clock = new();
        ClusterOptions options = new(Guid.NewGuid().ToString("N"), "first", "first", "127.0.0.1", "127.255.255.255", Port(), 1, true, Path.GetTempPath())
        {
            PeerTimeout = TimeSpan.FromSeconds(1), HeartbeatInterval = TimeSpan.FromMilliseconds(50), RequestTimeout = TimeSpan.FromMilliseconds(300),
        };

        PeerCluster first = new(options, Repository(), clock) { ReadinessCheck = _ => ValueTask.FromResult(false) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        PeerCluster second = new(options with { PeerId = "second", HostId = "second", NewCluster = false }, Repository(), clock)
        { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await first.StartAsync(timeout.Token);
        await second.StartAsync(timeout.Token);
        Assert.DoesNotContain(first.GetPeers(), peer => peer.Status == EPeerStatus.Ready);
        first.ReadinessCheck = _ => ValueTask.FromResult(true);
        await WaitForParticipationAsync(first, second, timeout.Token);
    }

    /// <summary>準備状態が下がっても、同じ実体で開始済みの実処理は元の結果だけを照会します。</summary>
    /// <returns>新規実行を許可せず、未完了結果を実体喪失と誤判定しない確認です。</returns>
    [Fact]
    public async Task StartedExecutionCanCompleteWhileItsPeerIsTemporarilyUnavailableAsync()
    {
        string id = Guid.NewGuid().ToString("N");
        int port = Port();
        await using PeerCluster first = Peer(Repository(), id, "first", port, true);
        await using PeerCluster second = Peer(Repository(), id, "second", port, false);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        second.RemoteExecutionHandler = async (_, token) =>
        {
            Interlocked.Increment(ref count);
            started.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            return NodeResult.Success(NodeValue.FromObject(42));
        };

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await first.StartAsync(timeout.Token);
        await second.StartAsync(timeout.Token);
        while (first.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, timeout.Token);
        }
        RemoteExecutionRequest request = new(Guid.NewGuid(), Guid.NewGuid(), "fixture", "revision", new("node", "test", NodeSettings.Schema("{}")),
            new Dictionary<string, NodeValue>(), "second", second.LocalInstanceId, DateTimeOffset.UtcNow.AddSeconds(10));
        Task<NodeResult> execution = first.ExecuteAsync(request, timeout.Token);
        NodeResult result;
        try
        {
            await TestCheckpoint.WaitAsync(started.Task, execution,
                response => $"リモートノードの開始前に要求が終了しました。{response.Outcome} / {response.ReasonCode}", timeout.Token);
            second.ReadinessCheck = _ => ValueTask.FromResult(false);
            while (first.GetPeers().Single(peer => peer.InstanceId == second.LocalInstanceId).Status != EPeerStatus.Unavailable)
            {
                await Task.Delay(20, timeout.Token);
            }
            Assert.False(execution.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            result = await execution.ConfigureAwait(true);
        }
        Assert.Equal(EOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, count);
    }

    /// <summary>長い遠隔実処理を一度だけ開始し、期限後は保存結果を照会します。</summary>
    /// <returns>実UDP検証完了。</returns>
    [Fact]
    public async Task LongRemoteExecutionCompletesThroughReadOnlyReceiptQuery()
    {
        RequestTestClock clock = new();
        int port = Port();
        string id = Guid.NewGuid().ToString("N");
        SqliteRepository firstRepository = Repository();
        SqliteRepository secondRepository = Repository();
        await using PeerCluster first = Peer(firstRepository, id, "first", port, true, clock);
        await first.StartAsync();
        await using PeerCluster second = Peer(secondRepository, id, "second", port, false, clock);
        int executions = 0;
        TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSecond = new(TaskCreationOptions.RunContinuationsAsynchronously);
        second.RemoteExecutionHandler = async (_, token) =>
        {
            if (Interlocked.Increment(ref executions) == 2)
            {
                clock.AdvanceAndResume(TimeSpan.Zero);
                secondStarted.TrySetResult();
                await releaseSecond.Task.WaitAsync(token).ConfigureAwait(false);
            }
            else
            {
                clock.AdvanceAndResume(TimeSpan.FromMilliseconds(500));
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
            return NodeResult.Success(NodeValue.FromObject(7));
        };

        await second.StartAsync();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await WaitForParticipationAsync(first, second, timeout.Token);
        second.SetLocalLogPort(34567);
        clock.Freeze();
        RemoteExecutionRequest request = new(Guid.NewGuid(), Guid.NewGuid(), "demo", "revision", new NodeDefinition("node", "test", NodeSettings.Schema("{}")), new Dictionary<string, NodeValue>(StringComparer.Ordinal), "second", second.LocalInstanceId, clock.GetUtcNow().AddMilliseconds(200));
        NodeResult result = await first.ExecuteAsync(request, timeout.Token);
        Assert.True(result.Outcome == EOutcome.Succeeded, $"Expected Succeeded, got {result.Outcome}. Reason: {result.ReasonCode}; executions: {executions}.");
        Assert.Equal(1, executions);
        Assert.True(request.ExpiresAt < clock.GetUtcNow());
        Assert.Equal(34567, first.GetPeers().Single(peer => peer.InstanceId == second.LocalInstanceId).LogPort);
        ClusterRequest command = new(request.Id, "node.execute", request.TargetPeerId, request.TargetInstanceId, request.ExpiresAt, NodeValue.FromObject(request));
        ClusterRequestStatus known = await first.QueryRequestAsync(command, timeout.Token);
        Assert.False(known.Running);
        Assert.Equal(EOutcome.Succeeded, known.Response!.Outcome);
        ClusterRequestStatus missing = await first.QueryRequestAsync(command with { Id = Guid.NewGuid() }, timeout.Token);
        Assert.Equal("Execution.ReceiptMissing", missing.Reason);
        Assert.Equal(1, executions);
        Assert.Single(await secondRepository.ListAsync("receipts:second"));
        clock.Freeze();
        RemoteExecutionRequest cancelled = request with { Id = Guid.NewGuid(), ExpiresAt = clock.GetUtcNow().AddSeconds(1) };
        using CancellationTokenSource caller = new();
        Task<NodeResult> execution = first.ExecuteAsync(cancelled, caller.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable executionLifetime = new TestTaskLifetime(execution, caller).ConfigureAwait(true);
        try
        {
            await TestCheckpoint.WaitAsync(secondStarted.Task, execution,
                response => $"リモートノードの開始前に要求が終了しました。{response.Outcome} / {response.ReasonCode}", timeout.Token);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await execution.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
        }
        finally
        {
            releaseSecond.TrySetResult();
        }
        ClusterRequest cancelledCommand = new(cancelled.Id, "node.execute", cancelled.TargetPeerId, cancelled.TargetInstanceId, cancelled.ExpiresAt, NodeValue.FromObject(cancelled));
        ClusterRequestStatus completed = await first.QueryRequestAsync(cancelledCommand, timeout.Token);
        while (completed.Response is null)
        {
            // 呼出側の取消後も続く実処理と保存完了を観測し、共有ホストの負荷を固定sleepで推測しません。
            await Task.Delay(20, timeout.Token);
            completed = await first.QueryRequestAsync(cancelledCommand, timeout.Token);
        }
        Assert.Equal(EOutcome.Succeeded, completed.Response.Outcome);
        Assert.Equal(2, executions);
    }

    /// <summary>既存Started記録の照会は処理を起動しません。</summary>
    /// <returns>検証完了。</returns>
    [Fact]
    public async Task MissingReceiptQueryDoesNotCreateStartedRecord()
    {
        SqliteRepository repository = Repository();
        await using PeerCluster peer = Peer(repository, Guid.NewGuid().ToString("N"), "first", Port(), true);
        await peer.StartAsync();
        ClusterRequest request = new(Guid.NewGuid(), "test", "first", peer.LocalInstanceId, DateTimeOffset.UtcNow.AddMinutes(1), NodeValue.Null);
        int executions = 0;
        peer.RegisterHandler("test", (command, token) =>
        {
            executions++;
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded));
        });

        peer.RegisterInspection("probe", (command, token) => Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(42))));
        Assert.Equal(EOutcome.NotExecuted, (await peer.InspectAsync(request)).Outcome);
        Assert.Equal(42, (await peer.InspectAsync(request with { Kind = "probe" })).Value!.Json.GetInt32());
        Assert.Equal(0, executions);
        Assert.Equal("Execution.ReceiptMissing", (await peer.QueryRequestAsync(request)).Reason);
        Assert.Empty(await repository.ListAsync("receipts:first"));
        await repository.ApplyBatchAsync(Guid.NewGuid(), [new DurableMutation("receipts:first", request.Id.ToString("N"), null, NodeValue.FromObject(new { Fingerprint = ContractJson.Hash(request), InstanceId = request.TargetInstanceId, request.ExpiresAt, Response = (ClusterResponse?)null }))]);
        ClusterRequestStatus interrupted = await peer.QueryRequestAsync(request);
        Assert.False(interrupted.Running);
        Assert.Null(interrupted.Response);
        Assert.Equal("Execution.StartedWithoutResult", interrupted.Reason);
    }

    /// <summary>全Peerの終了後に試験用の保存先を削除します。</summary>
    public void Dispose() => files.Dispose();

    /// <summary>参加できなかった場合は、両側の状態と同期失敗の理由を残します。</summary>
    /// <returns>通常参加の観測です。</returns>
    private static async Task WaitForParticipationAsync(PeerCluster first, PeerCluster second, CancellationToken cancellationToken = default)
    {
        try
        {
            while (first.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            string firstPeers = string.Join(", ", first.GetPeers().Select(peer => $"{peer.PeerId}:{peer.Status}"));
            string secondPeers = string.Join(", ", second.GetPeers().Select(peer => $"{peer.PeerId}:{peer.Status}"));
            Assert.Fail($"Peer participation did not complete. first=[{firstPeers}] sync={first.SynchronizationProblem}; second=[{secondPeers}] sync={second.SynchronizationProblem}");
        }
    }

    /// <summary>短い通信待ちだけを設定します。</summary>
    /// <returns>試験Peer。</returns>
    private static PeerCluster Peer(IDurableRepository repository, string id, string name, int port, bool fresh, TimeProvider? clock = null) => new(new ClusterOptions(id, name, name, "127.0.0.1", "127.255.255.255", port, 1, fresh, Path.GetTempPath()) { RequestTimeout = TimeSpan.FromMilliseconds(300), HeartbeatInterval = TimeSpan.FromMilliseconds(50) }, repository, clock) { ReadinessCheck = token => ValueTask.FromResult(true) };

    /// <summary>独立した保存先です。</summary>
    /// <returns>SQLite保存先。</returns>
    private SqliteRepository Repository() => new(Path.Combine(files.Root, Guid.NewGuid().ToString("N"), "state.db"));

    /// <summary>試験用ポートを取得します。</summary>
    /// <returns>UDP port。</returns>
    private static int Port()
    {
        using UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
