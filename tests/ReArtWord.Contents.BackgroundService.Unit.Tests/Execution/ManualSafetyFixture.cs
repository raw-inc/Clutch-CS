using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.Safety;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Execution;
using ReArtWord.Contents.BackgroundService.Infrastructure.Execution.Safety;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Execution;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;

/// <summary>実UDPと独立保存を持つPeerの停止・再起動を検証します。</summary>
internal sealed class ManualSafetyFixture(bool useCoreTimings = false, string? storageParent = null) : IAsyncDisposable
{
    private static TimeSpan WaitLimit => TimeSpan.FromSeconds(15);
    private static TimeSpan CheckInterval => TimeSpan.FromMilliseconds(25);
    private readonly List<(PeerCluster Cluster, ManualSafetyService Safety)> owned = [];
    private readonly List<RepositoryRuntime> repositories = [];
    private readonly string root = Path.Combine(storageParent ?? Path.GetTempPath(), "contents-safety-" + Guid.NewGuid().ToString("N"));
    private readonly string clusterId = Guid.NewGuid().ToString("N");
    private readonly int port = Port();

    /// <summary>処理を止めたまま応答期限を迎える試験に使う、通常より短い待ち時間です。</summary>
    internal static TimeSpan ShortRequestTimeout => TimeSpan.FromSeconds(3);

    /// <summary>通常判断を実際の参加状態から評価するノードです。</summary>
    public static NodeDefinition Node => new("node", "test", JsonSerializer.SerializeToElement(new { }), Safety: new(StopWhenSingleton: true, StopWhenDegraded: true));

    /// <summary>現在使用するPeerです。</summary>
    public Dictionary<string, PeerCluster> Peers
    {
        get;
    } = new(StringComparer.Ordinal);

    /// <summary>現在使用する人為安全操作です。</summary>
    public Dictionary<string, ManualSafetyService> Safety
    {
        get;
    } = new(StringComparer.Ordinal);

    /// <summary>再起動で保持する独立した保存領域です。</summary>
    public Dictionary<string, IDurableRepository> Repositories
    {
        get;
    } = new(StringComparer.Ordinal);

    /// <summary>指定した Peer を初期化して起動するか、前回の保存先を引き継いで再起動します。</summary>
    /// <returns>起動処理の完了です。</returns>
    public async Task StartAsync(string id, bool fresh = false, bool policyKnown = true, int? networkPort = null, TimeSpan? requestTimeout = null, CancellationToken cancellationToken = default)
    {
        if (!Repositories.TryGetValue(id, out IDurableRepository? repository))
        {
            // Coreと同じWAL・接続の所有期間で検証し、短いHeartbeatごとの接続再生成を避けます。
            RepositoryRuntime runtime = await RepositoryFactory.CreateRuntimeAsync(Path.Combine(root, id), id, new(), cancellationToken).ConfigureAwait(false);
            repositories.Add(runtime);
            repository = runtime.Repository;
            Repositories[id] = repository;
        }
        ClusterOptions options = new(clusterId, id, id, "127.0.0.1", "127.255.255.255", networkPort ?? port, 1, fresh, root);

        // 通信途絶の試験用に短縮した周期では、履歴整理などで通知が遅れただけでも相手が脱落します。
        // 共有保存の完了や明示的な離脱・再参加が前提の試験では、Core の既定値を使います。
        if (!useCoreTimings)
        {
            options = options with
            {
                HeartbeatInterval = TimeSpan.FromMilliseconds(80),
                PeerTimeout = TimeSpan.FromMilliseconds(450),
                RequestTimeout = ShortRequestTimeout,
            };
        }

        // 応答を遅らせる試験では、相手の生存判定を変えずに要求元の応答待ちだけを設定します。
        if (requestTimeout is { } responseLimit)
        {
            options = options with { RequestTimeout = responseLimit };
        }

        PeerCluster peer = new(options, repository) { ReadinessCheck = token => ValueTask.FromResult(true), LocalDetachedExecutionAllowed = command => string.Equals(command.Kind, "safety.change", StringComparison.Ordinal) };
        ManualSafetyService service = new(peer, repository);
        if (policyKnown)
        {
            NodeSafetyGate gate = new(peer);
            service.AutomaticStopCheck = (workflow, scope) => gate.IsAutomaticallyStopped(Node);
        }
        owned.Add((peer, service));
        Peers[id] = peer;
        Safety[id] = service;
        await peer.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>指定した元の実体だけを終了します。</summary>
    /// <returns>当該Peerの停止完了です。</returns>
    public Task StopAsync(string id, CancellationToken cancellationToken = default) => Peers[id].StopAsync(cancellationToken);

    /// <summary>変更要求を一度だけ送り、応答が不明な場合は元操作の結果を照会します。</summary>
    /// <returns>新しい変更を再送せずに成功を確認した受付結果です。</returns>
    internal async Task<DurableReceipt> ChangeAndConfirmAsync(string peer, ManualSafetyChange request, CancellationToken cancellationToken = default)
    {
        DurableReceipt result = await Safety[peer].ChangeAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == EOutcome.Unknown)
        {
            result = await ConfirmAsync(peer, result, cancellationToken).ConfigureAwait(false);
        }
        Assert.True(result.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(result));
        return result;
    }

    /// <summary>元要求だけを照会し、確定後に現在の状態を取り込みます。</summary>
    /// <returns>元の操作IDに対応する確定結果です。</returns>
    internal async Task<DurableReceipt> ConfirmAsync(string peer, DurableReceipt result, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (result.Outcome == EOutcome.Unknown)
        {
            try
            {
                await Task.Delay(25, timeout.Token).ConfigureAwait(false);
                DurableReceipt? observed = await Safety[peer].GetOperationAsync(result.OperationId, timeout.Token).ConfigureAwait(false);
                Assert.NotNull(observed);
                result = observed;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
        Assert.True(result.Outcome != EOutcome.Unknown, JsonSerializer.Serialize(result));
        await Safety[peer].RefreshAsync(timeout.Token).ConfigureAwait(false);
        return result;
    }

    /// <summary>保存開始時の参加者が試験で想定した実体と一致し、それぞれに成功の記録があることを確認します。</summary>
    /// <returns>指定がなければ、起動したすべての Peer の保存結果を検証します。</returns>
    internal async Task AssertSharedSaveAsync(string owner, Guid operationId, IReadOnlyCollection<string>? participants = null, CancellationToken cancellationToken = default)
    {
        DurableEntry? members = await Repositories[owner].ReadAsync("cluster:replication-members", operationId.ToString("N"), cancellationToken).ConfigureAwait(false);
        PeerInfo[] confirmed = Assert.IsType<DurableEntry>(members).Value!.Json.Deserialize<PeerInfo[]>()!;

        // 保存後の Ready 一覧から期待値を作ると、保存中に相手が脱落した場合に見逃します。
        participants ??= Peers.Keys;
        Assert.Equal(participants.Select(id => (PeerId: id, InstanceId: Peers[id].LocalInstanceId)).OrderBy(item => item.PeerId, StringComparer.Ordinal),
            confirmed.Select(peer => (peer.PeerId, peer.InstanceId)).OrderBy(item => item.PeerId, StringComparer.Ordinal));
        foreach (string id in participants)
        {
            DurableReceipt? receipt = await Repositories[id].ReadReceiptAsync(operationId, cancellationToken).ConfigureAwait(false);
            Assert.True(receipt?.Outcome == EOutcome.Succeeded, $"operation={operationId:N}, peer={id}, result={receipt?.Outcome}, reason={receipt?.Reason}; {Describe(Peers[id])}");
        }
    }

    /// <summary>片側にだけ残った参加記録や、再起動前の同名 Peer を数えて次の操作に進まないようにします。</summary>
    /// <returns>双方で現在の実体と参加状態を確認したときの、先頭の Peer から見た一覧です。</returns>
    internal static async Task<PeerInfo[]> WaitForPairAsync(PeerCluster first, PeerCluster second, EPeerStatus firstStatus = EPeerStatus.Ready, CancellationToken cancellationToken = default)
    {
        // 履歴整理や離脱の前に届いた Ready ではなく、待機を始めてから双方が受け取った通知を使います。
        Stopwatch waiting = Stopwatch.StartNew();
        IReadOnlyList<PeerInfo> members = [];
        await WaitAsync(() => CurrentPair(first, second, waiting, firstStatus, out members), cancellationToken).ConfigureAwait(false);
        return members.ToArray();
    }

    /// <summary>再参加した Peer が相手の確定版を取り込んだことを、保存先を変更せずに確認します。</summary>
    /// <returns>双方の現在の実体と、受信側の対象キーの版がそろうまでの待機です。</returns>
    internal static async Task WaitForTransferAsync(PeerCluster sender, PeerCluster receiver, IDurableRepository destination,
        (string Scope, string Key, string Version) expected, TimeSpan? limit = null, CancellationToken cancellationToken = default){
        ArgumentException.ThrowIfNullOrEmpty(expected.Version);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit ?? WaitLimit);
        Stopwatch waiting = Stopwatch.StartNew();
        string? observed = null;
        try
        {
            // 単独復旧した Peer は Ready のまま同期します。背景取得の件数がまだ登録されていない時点と
            // 取得済みの時点は区別できないため、引き継ぐキーの版を直接確認します。
            observed = await ReadVersionAsync().ConfigureAwait(false);
            while (!string.Equals(observed, expected.Version, StringComparison.Ordinal) || !CurrentPair(sender, receiver, waiting, EPeerStatus.Ready, out _))
            {
                await Task.Delay(CheckInterval, timeout.Token).ConfigureAwait(false);
                observed = await ReadVersionAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Assert.Fail($"Transfer timed out: {expected.Scope}/{expected.Key}; expected={expected.Version}, observed={observed ?? "missing"}; "
                + $"sender={Describe(sender)}; receiver={Describe(receiver)}");
        }

        async ValueTask<string?> ReadVersionAsync()
            => (await destination.ReadAsync(expected.Scope, expected.Key, timeout.Token).ConfigureAwait(false))?.Version;
    }

    /// <summary>共有保存や引き継ぎの失敗時に、両側が認識していた実体と同期状態を照合するための情報です。</summary>
    /// <returns>この Peer から見た参加者と同期の診断です。</returns>
    internal static string Describe(PeerCluster cluster)
    {
        string participants = string.Join(", ", cluster.GetPeers().Select(peer => $"{peer.PeerId}/{peer.InstanceId:N}={peer.Status}"));
        return $"{cluster.LocalPeerId}/{cluster.LocalInstanceId:N} [{participants}] sync={cluster.SynchronizationProblem ?? "-"} history={cluster.HistorySynchronization}";
    }

    /// <summary>再起動前の同名 Peer や、待機を始める前に受信した参加通知を除きます。</summary>
    /// <returns>現在の実体が互いの状態を確認できていれば true です。</returns>
    private static bool CurrentPair(PeerCluster first, PeerCluster second, Stopwatch waiting, EPeerStatus firstStatus, out IReadOnlyList<PeerInfo> members)
    {
        members = first.GetPeers();
        return Matches(first, members) && Matches(second, second.GetPeers());

        bool Matches(PeerCluster observer, IReadOnlyList<PeerInfo> peers)
        {
            return peers.Count == 2 && Current(first, firstStatus) && Current(second, EPeerStatus.Ready);

            bool Current(PeerCluster member, EPeerStatus status)
                => peers.Any(peer => peer.InstanceId == member.LocalInstanceId && string.Equals(peer.PeerId, member.LocalPeerId, StringComparison.Ordinal)
                    && peer.Status == status && (peer.InstanceId == observer.LocalInstanceId || peer.ObservationAge is { } age && age.Elapsed <= waiting.Elapsed));
        }
    }

    /// <summary>件数だけで他Peerの同期中状態を目的の停止と取り違えません。</summary>
    /// <returns>同じ観測一覧で各Peerの期待状態が成立するまでの待機です。</returns>
    internal Task WaitForStatesAsync(string observer, IReadOnlyList<(string PeerId, EPeerStatus Status)> expected, CancellationToken cancellationToken = default)
    {
        return WaitAsync(() =>
        {
            IReadOnlyList<PeerInfo> peers = Peers[observer].GetPeers();
            return expected.All(item => peers.Any(peer => string.Equals(peer.PeerId, item.PeerId, StringComparison.Ordinal)
                && peer.Status == item.Status && (item.Status != EPeerStatus.Ready || peer.InstanceId == Peers[item.PeerId].LocalInstanceId)));
        }, cancellationToken);
    }

    /// <summary>指定側から見えるReady集合を待ちます。</summary>
    /// <returns>実観測の完了です。</returns>
    public static async Task WaitAsync(Func<bool> condition, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WaitLimit);
        while (!condition())
        {
            await Task.Delay(CheckInterval, timeout.Token).ConfigureAwait(false);
        }
    }

    /// <summary>所有実体を終了してから受入・取込の同期資源を解放します。</summary>
    /// <returns>全所有Peerの解放完了です。</returns>
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        foreach ((PeerCluster cluster, ManualSafetyService safety) in owned.AsEnumerable().Reverse())
        {
            await ((IAsyncDisposable)cluster).DisposeAsync().ConfigureAwait(false);
            safety.Dispose();
        }
        foreach (RepositoryRuntime repository in repositories)
        {
            repository.Dispose();
        }
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>この試験用の空UDPportを取得します。</summary>
    /// <returns>利用するポートです。</returns>
    private static int Port()
    {
        using UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
