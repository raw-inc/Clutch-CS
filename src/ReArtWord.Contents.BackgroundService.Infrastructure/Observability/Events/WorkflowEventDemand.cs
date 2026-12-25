using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Observability.Events;

/// <summary>送信側が全受信先の購読なしを確認できた短い期間だけ、事象の転送を省きます。</summary>
internal sealed class WorkflowEventDemand
{
    // 「購読なし」は照会開始から最大 2 秒だけ有効です。通常は半分の時間で更新します。
    // 購読開始時に送信再開の応答が失われても、この期間を過ぎれば相手は必ず通常の送信に戻ります。
    private static readonly TimeSpan lifetime = TimeSpan.FromSeconds(2);
    internal static string Query => "workflow.events.subscribers";
    internal static string Resume => "workflow.events.resume";

    private readonly PeerCluster cluster;
    private readonly WorkflowEventHub hub;
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Grant> grants = [];
    private long lastPublication = Stopwatch.GetTimestamp();
    private long generation;
    private QuietPeriod? quiet;

    /// <summary>通常の通信や生存通知の形式を変えず、現在の起動実体にだけ問い合わせます。</summary>
    internal WorkflowEventDemand(PeerCluster cluster, WorkflowEventHub hub)
    {
        this.cluster = cluster;
        this.hub = hub;
        cluster.RegisterInspection(Query, ReadAsync);
        cluster.RegisterInspection(Resume, ResumeAsync);
    }

    /// <summary>送信ごとに参加一覧の複製や通信を行わず、参加者の変更は直ちに反映します。</summary>
    internal bool NeedsRemote
    {
        get
        {
            Volatile.Write(ref lastPublication, Stopwatch.GetTimestamp());
            QuietPeriod? confirmed = Volatile.Read(ref quiet);
            return confirmed is null || confirmed.Membership != cluster.RemotePresenceRevision
                || confirmed.Generation != Volatile.Read(ref generation) || lifetime <= Stopwatch.GetElapsedTime(confirmed.Started);
        }
    }

    /// <summary>未対応の旧版や応答がない実体が一つでもあれば、従来の配信を続けます。</summary>
    /// <returns>発行処理を待たせずに購読先を確認する処理です。</returns>
    internal async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using PeriodicTimer timer = new(lifetime / 2);
        do
        {
            // 各 PC が互いに問い合わせ続けないよう、通知が 4 秒間ないときは照会を休止します。
            // 再開直後は確認が揃うまで転送し、最初の通知を失わないようにします。
            if (lifetime * 2 <= Stopwatch.GetElapsedTime(Volatile.Read(ref lastPublication)))
            {
                Volatile.Write(ref quiet, null);
                continue;
            }
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timer.Period);
            await RefreshAsync(deadline.Token).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>参加者を固定した一巡の照会です。一台でも転送が必要なら全員への確認を続けません。</summary>
    /// <returns>確認できた時点から応答待ちの時間も含めて抑制します。</returns>
    internal async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        long revision = cluster.RemotePresenceRevision;
        long epoch = Volatile.Read(ref generation);
        long started = Stopwatch.GetTimestamp();
        IEnumerable<PeerInfo> peers = cluster.GetPeers().Where(peer => peer.InstanceId != cluster.LocalInstanceId
            && peer.Status is not (EPeerStatus.Unavailable or EPeerStatus.Detached));

        // 参加台数に比例して同時接続が増えないようにします。確認の予算を使い切った場合も転送を続けます。
        foreach (PeerInfo[] group in peers.Chunk(8))
        {
            bool[] unused = await Task.WhenAll(group.Select(peer => InspectAsync(peer.PeerId, peer.InstanceId, false, cancellationToken))).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || !unused.All(value => value))
            {
                Volatile.Write(ref quiet, null);
                return;
            }
        }
        Volatile.Write(ref quiet, new QuietPeriod(revision, epoch, started));
    }

    /// <summary>購読を登録してから、抑制を許した相手だけに再開を依頼します。</summary>
    /// <returns>受信ノードを Listening として公開できる時点です。</returns>
    internal async ValueTask ConfirmAsync(CancellationToken cancellationToken = default)
    {
        Grant[] pending;
        using (gate.EnterScope())
        {
            RemoveExpired();
            pending = grants.Values.ToArray();
        }
        if (pending.Length == 0)
        {
            return;
        }

        // 相手の時計ではなくこちらの応答時点から測ります。相手の照会開始は必ずそれより前です。
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(lifetime);
        bool acknowledged = true;
        foreach (Grant[] group in pending.Chunk(8))
        {
            bool[] resumed = await Task.WhenAll(group.Select(grant => InspectAsync(grant.Peer, grant.Instance, true, deadline.Token))).ConfigureAwait(false);
            acknowledged &= resumed.All(value => value);
            if (deadline.IsCancellationRequested)
            {
                break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!acknowledged)
        {
            TimeSpan remaining = lifetime - Stopwatch.GetElapsedTime(pending.Max(grant => grant.Started));
            if (TimeSpan.Zero < remaining)
            {
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            }
        }
        using (gate.EnterScope())
        {
            foreach (Grant grant in pending)
            {
                if (grants.GetValueOrDefault(grant.Instance) == grant)
                {
                    grants.Remove(grant.Instance);
                }
            }
        }
    }

    /// <summary>購読開始と同じ排他区間で、抑制を許した送信元を記録します。</summary>
    /// <returns>送信元が確認できない場合も、転送を継続するように伝えます。</returns>
    private Task<ClusterResponse> ReadAsync(ClusterRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Guid instance = request.Payload.Json.GetGuid();
        PeerInfo? sender = cluster.GetPeers().FirstOrDefault(peer => peer.InstanceId == instance);
        bool needed = true;
        using (gate.EnterScope())
        {
            if (1024 <= grants.Count)
            {
                RemoveExpired();
            }
            if (sender is not null && !hub.HasSubscribers && (grants.ContainsKey(instance) || grants.Count < 1024))
            {
                grants[instance] = new(sender.PeerId, instance, Stopwatch.GetTimestamp());
                needed = false;
            }
        }
        return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(needed)));
    }

    /// <summary>失効した確認は再開要求の対象にせず、再起動を繰り返しても保持し続けません。</summary>
    private void RemoveExpired()
    {
        foreach (Grant grant in grants.Values)
        {
            if (lifetime <= Stopwatch.GetElapsedTime(grant.Started))
            {
                grants.Remove(grant.Instance);
            }
        }
    }

    /// <summary>再開要求より前に始まった照会は、後から応答しても抑制の根拠にしません。</summary>
    /// <returns>受信側が購読開始を通知できることの確認です。</returns>
    private Task<ClusterResponse> ResumeAsync(ClusterRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref generation);
        return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(true)));
    }

    /// <summary>登録した起動実体の明示的な応答だけを採用します。</summary>
    /// <returns>未対応・取消・通信エラーは未確認です。</returns>
    private async Task<bool> InspectAsync(string peer, Guid instance, bool resume, CancellationToken cancellationToken = default)
    {
        try
        {
            string kind = resume ? Resume
                                 : Query;
            ClusterRequest request = ClusterRequest.Start(kind, peer, instance, lifetime, NodeValue.FromObject(cluster.LocalInstanceId));
            ClusterResponse result = await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false);
            return result.Outcome == EOutcome.Succeeded && result.Value?.Json.ValueKind == (resume ? JsonValueKind.True
                                                                                                   : JsonValueKind.False);
        }
        catch (Exception error) when (error is IOException or SocketException or JsonException or InvalidOperationException or OperationCanceledException or InvalidDataException or TimeoutException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>当該起動実体に対し「購読なし」と回答した時点です。</summary>
    private sealed record Grant(string Peer, Guid Instance, long Started);

    /// <summary>参加集合・再開通知を照合できる一巡の確認結果です。</summary>
    private sealed record QuietPeriod(long Membership, long Generation, long Started);
}
