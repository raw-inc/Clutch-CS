using System.Diagnostics;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Testing.Performance;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>同じ DB で起動し直す実 Core と、停止しても残る試験側の観測記録を管理します。</summary>
internal sealed class FailoverCluster : IAsyncDisposable
{
    private readonly ITestOutputHelper output;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private TimeSpan launch;
    private TimeSpan identity;
    private TimeSpan convergence;
    private TimeSpan shutdown;
    private readonly Dictionary<string, CorePeer> peers;
    private readonly Dictionary<string, Guid> live = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> previous = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> processes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDurableRepository> stores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> last = new(StringComparer.Ordinal);

    /// <summary>優先度は A、B、C の順。実体が替わっても Peer ごとの保存先と Host は固定します。</summary>
    internal FailoverCluster(ITestOutputHelper output, string members, int seed = 0)
    {
        this.output = output;
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        ClusterId = cluster;
        ClusterPort = port;
        peers = members.Select(letter => letter.ToString()).ToDictionary(id => id,
            id => new CorePeer(cluster, id, port, id is "a", "host-" + id, 100 - id[0] + 'a'), StringComparer.Ordinal);
        Trace(new { cluster, members, seed });
    }

    /// <summary>試験中に照合先の起動を制御するための隔離クラスタです。</summary>
    internal string ClusterId
    {
        get;
    }

    /// <summary>この試験専用のループバック通信に使用します。</summary>
    internal int ClusterPort
    {
        get;
    }

    internal CorePeer this[string id] => peers[id];
    internal IEnumerable<string> Live => live.Keys.Order(StringComparer.Ordinal);

    /// <summary>前回の起動 ID を誤って参照しないよう、稼働中の Peer に限ります。</summary>
    /// <returns>起動時に照合した現在の実体です。</returns>
    internal Guid Instance(string id) => live[id];

    /// <summary>停止中も同じ保存先を調べられるようにします。</summary>
    /// <returns>対象の Core と同じ用途別の保存先です。</returns>
    internal IDurableRepository Store(string id) => stores[id];

    /// <summary>同一プロセスの資源使用量を比較できるよう、起動時の PID と実体を対応付けます。</summary>
    /// <returns>指定した Core の資源使用量です。</returns>
    internal ProcessResourceSample Sample(string id) => ProcessResourceSample.Capture(processes[id]);

    /// <summary>落ちたプロセスのログを必要とせずに、最後に到達した段階を再構成できる記録です。</summary>
    internal void Trace(object data) => output.WriteLine("{0:F0} ms {1}", elapsed.Elapsed.TotalMilliseconds, JsonSerializer.Serialize(data, ContractJson.Options));

    /// <summary>起動のたびに管理 API と実際の子プロセスの一致を確認し、直前の実体を再利用しません。</summary>
    /// <returns>各 Core の起動確認です。参加の完了は別に観測します。</returns>
    internal async Task StartAsync(string members)
    {
        foreach (char letter in members)
        {
            string id = letter.ToString();
            Assert.False(live.ContainsKey(id));
            TimeSpan start = elapsed.Elapsed;
            JsonElement health = await peers[id].StartAsync().ConfigureAwait(false);
            launch += peers[id].LaunchDuration;
            identity += elapsed.Elapsed - start - peers[id].LaunchDuration;
            Guid instance = health.GetProperty("instanceId").GetGuid();
            Assert.NotEqual(previous.GetValueOrDefault(id), instance);
            previous[id] = instance;
            live.Add(id, instance);
            processes[id] = health.GetProperty("processId").GetInt32();
            stores[id] = await HistoryRetentionFixture.OpenAsync(peers[id], id).ConfigureAwait(false);
            Trace(new { started = id, instance, pid = processes[id] });
        }
    }

    /// <summary>プロセス終了を確認してから次の停止や復帰に進みます。</summary>
    /// <returns>停止した実体の記録です。</returns>
    internal async Task StopAsync(string id)
    {
        Guid instance = live[id];
        TimeSpan start = elapsed.Elapsed;
        await peers[id].StopAsync().ConfigureAwait(false);
        shutdown += elapsed.Elapsed - start;
        live.Remove(id);
        last.Remove(id);
        Trace(new { stopped = id, instance, remaining = Live.ToArray() });
    }

    /// <summary>通知・現在値・背景同期の完了を分けて観測し、古い実体の Ready を数えません。</summary>
    /// <returns>全員が同じ参加実体と Coordinator を確認したときの状態です。</returns>
    internal Task<Observation[]> JoinAsync(bool waitingForConfirmation = false) => WaitForMembersAsync(false, waitingForConfirmation);

    /// <summary>次の入力を送るために、稼働中の全実体と共有版を確認します。</summary>
    /// <returns>停止中の相手がいなければ、全員復帰時と同じ条件で確認します。</returns>
    internal Task<Observation[]> SurvivorsAsync() => WaitForMembersAsync(live.Count < previous.Count, false);

    /// <summary>欠員中と全員復帰後で、確認すべき転送を区別します。</summary>
    /// <returns>全稼働実体から見た参加状態です。</returns>
    private async Task<Observation[]> WaitForMembersAsync(bool survivors, bool waitingForConfirmation, CancellationToken cancellationToken = default)
    {
        TimeSpan start = elapsed.Elapsed;
        Observation[] observed = [];
        string phase = survivors ? "survivors "
                                 : "join ";
        await UntilAsync(phase + string.Join(',', Live), async token =>
        {
            observed = await ObserveAsync(token).ConfigureAwait(false);
            if (!observed.All(view => FailoverParticipation.Matches(view, live, previous, survivors, waitingForConfirmation)))
            {
                return false;
            }
            string[] versions = await Task.WhenAll(Live.Select(id => stores[id].GetSharedVersionAsync(token).AsTask())).ConfigureAwait(false);
            if (!FailoverParticipation.VersionsMatch(versions, live.Count))
            {
                return false;
            }
            if (survivors)
            {
                foreach (string id in Live)
                {
                    IDurableRepository store = stores[id];
                    if ((await store.GetConflictsAsync(string.Empty, token).ConfigureAwait(false)).Count != 0
                        || 0 < (await store.ReadCurrentStateAsync(token).ConfigureAwait(false)).PendingOperations?.Count)
                    {
                        return false;
                    }
                }
            }
            Trace(new { shared = versions[0] });
            return true;
        }, cancellationToken).ConfigureAwait(false);
        convergence += elapsed.Elapsed - start;
        return observed;
    }

    /// <summary>同じ Peer ID の旧実体や、停止した相手をまだ参加中と見ている状態は除きます。</summary>
    /// <returns>全稼働実体の合意と背景補完の完了です。</returns>
    internal bool Ready(Observation view) => Participating(view, false);

    /// <summary>元の参加者が欠けている区間だけ、複製元にその未確認理由があることを要求します。</summary>
    /// <returns>今回の参加状況と、以前の操作の確認状況がともに期待どおりかです。</returns>
    internal bool Participating(Observation view, bool waitingForConfirmation)
        => FailoverParticipation.Matches(view, live, previous, live.Count < previous.Count && !waitingForConfirmation, waitingForConfirmation);

    /// <summary>同じ時期に各 Peer を直接照会します。待受ポートの排他を単一担当の根拠にはしません。</summary>
    /// <returns>起動実体・選出結果・実際の待受・補完状況です。</returns>
    internal async Task<Observation[]> ObserveAsync(CancellationToken cancellationToken = default)
    {
        Observation[] views = await Task.WhenAll(Live.Select(id => ReadAsync(id, cancellationToken))).ConfigureAwait(false);
        foreach (Observation view in views)
        {
            string description = JsonSerializer.Serialize(new
            {
                view.Id, view.Instance, view.Owner, view.State, view.Problem, view.Failures, view.ReadinessProblem, view.Pending, view.SourceProblems,
                peers = view.Peers.Select(peer => new { peer.PeerId, peer.InstanceId, peer.Status }),
                listeners = view.Listening.Select(source => new { source.NodeId, source.Id, source.Status.Message }),
            }, ContractJson.Options);
            if (!string.Equals(last.GetValueOrDefault(view.Id), description, StringComparison.Ordinal))
            {
                output.WriteLine("{0:F0} ms {1}", elapsed.Elapsed.TotalMilliseconds, description);
                last[view.Id] = description;
            }
        }

        // 全員が相手の現在の実体を認識してからは、選出の合意や履歴補完の途中も二重待受を許しません。
        if (views.All(view => live.All(pair => view.Peers.Any(peer => peer.InstanceId == pair.Value && peer.Status == EPeerStatus.Ready))))
        {
            Assert.InRange(views.SelectMany(view => view.Listening).Count(item => item.WorkflowId is FailoverProbe.Workflow && item.NodeId is "input"), 0, 1);
        }
        return views;
    }

    /// <summary>未到達の段階を成功とせず、最後に確認した各実体の状態を試験出力に残します。</summary>
    /// <returns>通常の Core 待ち、または大規模再参加試験と同じ収束上限内での条件成立です。</returns>
    internal async Task UntilAsync(string phase, Func<CancellationToken, Task<bool>> condition, CancellationToken cancellationToken = default)
    {
        Trace(new { waiting = phase });
        try
        {
            if (6 <= peers.Count)
            {
                await CorePeer.WaitAsync(condition, TimeSpan.FromSeconds(150), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await CorePeer.WaitAsync(condition, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Assert.Fail("未到達: " + phase + Environment.NewLine + string.Join(Environment.NewLine, last.Values));
        }
        Trace(new { reached = phase });
    }

    /// <summary>独立 DB を残し、試験が起動したすべてのプロセスと観測用ソケットを回収します。</summary>
    /// <returns>停止済みの参加者を含む後片付けです。</returns>
    public async ValueTask DisposeAsync()
    {
        // 同時に止める複数の Core は、最後の一台を回収するまでを一つの区間として数えます。
        TimeSpan start = elapsed.Elapsed;
        await Task.WhenAll(peers.Values.Select(peer => ((IAsyncDisposable)peer).DisposeAsync().AsTask())).ConfigureAwait(false);
        TimeSpan other = start - launch - identity - convergence - shutdown;
        shutdown += elapsed.Elapsed - start;
        Trace(new
        {
            launchMs = launch.TotalMilliseconds, identityMs = identity.TotalMilliseconds, convergenceMs = convergence.TotalMilliseconds,
            operationsAndSetupMs = other.TotalMilliseconds, shutdownMs = shutdown.TotalMilliseconds,
        });
    }

    /// <summary>観測結果を取得したプロセスが試験の指定した実体であることも検査します。</summary>
    /// <returns>この Core から直接得た参加状態です。</returns>
    internal async Task<Observation> ReadAsync(string id, CancellationToken cancellationToken = default)
    {
        JsonElement state = await peers[id].GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false);
        Assert.Equal(live[id], state.GetProperty("instanceId").GetGuid());
        return new(id, live[id], state.GetProperty("coordinator").GetString(), state.GetProperty("status").Deserialize<EPeerStatus>(ContractJson.Options),
            state.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!,
            state.GetProperty("sources").Deserialize<SourceExecutionInfo[]>(ContractJson.Options)!.Where(source => source.Status.State == ESourceState.Listening).ToArray(),
            state.GetProperty("historySynchronization").GetProperty("pending").GetInt64(), state.GetProperty("synchronizationProblem").GetString(),
            state.GetProperty("automaticSourceProblems"), state.GetProperty("synchronizationFailures").Deserialize<PeerSynchronizationFailure[]>(ContractJson.Options)!,
            state.GetProperty("readinessProblem").GetString());
    }

    /// <summary>過去のセッションと区別した、現在の稼働状況です。</summary>
    internal sealed record Observation(string Id, Guid Instance, string? Owner, EPeerStatus State, PeerInfo[] Peers, SourceExecutionInfo[] Listening,
        long Pending, string? Problem, JsonElement SourceProblems, PeerSynchronizationFailure[] Failures, string? ReadinessProblem);
}
