using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence.InternalData;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Testing.Performance;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>7つの独立したCore・DBを所有し、強制終了の順序と復帰条件を記録します。</summary>
internal sealed class RestartCluster : IAsyncDisposable
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly List<object> events = [];
    private readonly List<object> observations = [];
    private readonly Dictionary<int, int> processes = [];
    private readonly Dictionary<CorePeer, SqliteRepository> stores = [];

    /// <summary>固有クラスタと試験専用ポートで7台相当を構成します。</summary>
    internal RestartCluster(int seed)
    {
        Id = "restart-" + seed.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        Port = CorePeer.AvailablePort();
        Peers = Enumerable.Range(0, 7).Select(index => new CorePeer(Id, "p" + index.ToString(CultureInfo.InvariantCulture), Port, index == 0,
            "host-" + index.ToString(CultureInfo.InvariantCulture), 1000 - index * 100)).ToArray();
    }

    /// <summary>本番と一致しないクラスタ識別です。</summary>
    internal string Id
    {
        get;
    }

    /// <summary>ループバックの発見用ポートです。</summary>
    internal int Port
    {
        get;
    }

    /// <summary>今回だけの実プロセスです。</summary>
    internal CorePeer[] Peers
    {
        get;
    }

    /// <summary>送信側が停止済みプロセスを新規選択しないための状態です。</summary>
    internal int[] Online
    {
        get;
    } = new int[7];

    /// <summary>停止・再起動の順番と実時刻です。</summary>
    internal IReadOnlyList<object> Events => events;

    /// <summary>同一プロセスの資源観測と復帰待ち時の実状態です。</summary>
    internal IReadOnlyList<object> Observations => observations;

    /// <summary>止める前のPIDを保全し、対象の所有processだけを強制終了します。</summary>
    /// <returns>完全終了の確認です。</returns>
    internal async Task StopAsync(int index, string? writingPeer, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref Online[index], 0);
        events.Add(new { action = "stop", peer = index, milliseconds = elapsed.Elapsed.TotalMilliseconds, writingPeer });
        await Peers[index].StopAsync(cancellationToken).ConfigureAwait(false);
        processes.Remove(index);
    }

    /// <summary>同じDBから新実体を起動します。全員Readyになる前にも次の相手を起動できます。</summary>
    /// <returns>新実体の管理窓口の確認です。</returns>
    internal async Task StartAsync(int index, CancellationToken cancellationToken = default)
    {
        events.Add(new { action = "start", peer = index, milliseconds = elapsed.Elapsed.TotalMilliseconds });
        CorePeer peer = Peers[index];
        if (!stores.ContainsKey(peer))
        {
            // 記録の照合中にテーブルの初期化が走らないよう、初回起動前に保存先を開きます。
            stores.Add(peer, new SqliteRepository(Path.Combine(peer.DirectoryPath, "state", "state.db")));
        }
        JsonElement health = await peer.StartAsync(cancellationToken).ConfigureAwait(false);
        processes[index] = health.GetProperty("processId").GetInt32();
        Volatile.Write(ref Online[index], 1);
    }

    /// <summary>自然なGCとCPU・論理I/Oを、再起動で変わるPIDに紐付けて残します。</summary>
    internal void Capture(string phase)
    {
        observations.Add(new { phase, milliseconds = elapsed.Elapsed.TotalMilliseconds, samples = processes.Values.Select(ProcessResourceSample.Capture).ToArray() });
    }

    /// <summary>全員の Ready、背景補完、単一の入力担当が実際に受信できる状態を確認します。</summary>
    /// <returns>連続して確認した全Peerの状態です。</returns>
    internal async Task WaitReadyAsync(CancellationToken cancellationToken = default)
    {
        RestartListenerWindow window = new();
        await CorePeer.WaitAsync(async token =>
        {
            List<JsonElement> health = [];
            bool ready = true;
            foreach (CorePeer peer in Peers)
            {
                try
                {
                    JsonElement state = await peer.GetAsync<JsonElement>("health", token).ConfigureAwait(false);
                    health.Add(state);
                    ready &= state.GetProperty("ready").GetBoolean() && state.GetProperty("synchronizationProblem").ValueKind == JsonValueKind.Null
                        && state.GetProperty("historySynchronization").GetProperty("pending").GetInt64() == 0;
                }
                catch (InvalidOperationException error)
                {
                    ready = false;
                    health.Add(JsonSerializer.SerializeToElement(new { peer.DirectoryPath, problem = error.Message }));
                }
            }
            observations.Add(new { phase = "readiness", milliseconds = elapsed.Elapsed.TotalMilliseconds, health });

            RestartListenerWindow.Confirmation? current = null;
            if (ready)
            {
                current = await ConfirmListenerAsync(health, token).ConfigureAwait(false);
            }
            if (window.Observe(current))
            {
                return true;
            }
            await Task.Delay(350, token).ConfigureAwait(false);
            return false;
        }, TimeSpan.FromSeconds(150), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>古い実体の通知や終了済みセッションを除き、選出と実際の待受を全員に照会します。</summary>
    /// <returns>全 Core が同じ参加実体と担当を確認したときだけ、その待受を返します。</returns>
    private async Task<RestartListenerWindow.Confirmation?> ConfirmListenerAsync(List<JsonElement> health, CancellationToken cancellationToken)
    {
        Guid[] instances = health.Select(item => item.GetProperty("instanceId").GetGuid()).Order().ToArray();
        List<SourceExecutionInfo> listening = [];
        HashSet<string> owners = new(StringComparer.Ordinal);
        List<PeerInfo> participants = [];
        bool pending = false;
        foreach ((CorePeer peer, JsonElement expected) in Peers.Zip(health))
        {
            JsonElement status;
            try
            {
                status = await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException error)
            {
                observations.Add(new { phase = "listener", milliseconds = elapsed.Elapsed.TotalMilliseconds, peer.DirectoryPath, problem = error.Message });
                return null;
            }
            PeerInfo[] members = status.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
            SourceExecutionInfo[] active = status.GetProperty("sources").Deserialize<SourceExecutionInfo[]>(ContractJson.Options)!.Where(source =>
                source.WorkflowId is RestartListenerWindow.Workflow && source.NodeId is RestartListenerWindow.Input
                    && source.Result is null && source.Status.State == ESourceState.Listening).ToArray();
            string? owner = status.GetProperty("coordinator").GetString();
            JsonElement problems = status.GetProperty("automaticSourceProblems");
            observations.Add(new { phase = "listener", milliseconds = elapsed.Elapsed.TotalMilliseconds, peer = status.GetProperty("peerId"),
                instance = status.GetProperty("instanceId"), owner, active, problems });

            Guid instance = status.GetProperty("instanceId").GetGuid();
            Guid expectedInstance = expected.GetProperty("instanceId").GetGuid();
            if (owner is null || instance != expectedInstance
                || !instances.SequenceEqual(members.Where(member => member.Status == EPeerStatus.Ready).Select(member => member.InstanceId).Order()))
            {
                return null;
            }
            PeerInfo local = members.Single(member => member.InstanceId == instance);
            participants.Add(local);
            pending |= RestartListenerWindow.Pending(problems.Deserialize<AutomaticSourceProblem[]>(ContractJson.Options)!)
                || active.Any(source => source.PeerInstanceId != instance || !string.Equals(source.PeerId, local.PeerId, StringComparison.Ordinal));
            owners.Add(owner);
            listening.AddRange(active);
        }
        Assert.InRange(listening.Count, 0, 1);
        if (pending || owners.Count != 1 || listening.Count != 1)
        {
            return null;
        }
        return await ConfirmAssignmentAsync(owners.Single(), listening[0], participants, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>参加直後の旧セッションは Listening でも、次の入力時に担当外と判定されることがあります。</summary>
    /// <returns>全台で現在の担当を保存した操作と、実際の待受の組み合わせです。</returns>
    private async Task<RestartListenerWindow.Confirmation?> ConfirmAssignmentAsync(string owner, SourceExecutionInfo listener, IReadOnlyList<PeerInfo> participants, CancellationToken cancellationToken)
    {
        string scope = SourcePcAssignments.ScopePrefix + listener.WorkflowId;
        string? version = null;
        Guid operation = Guid.Empty;
        foreach ((CorePeer peer, SqliteRepository store) in stores)
        {
            (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await store.ReadWithConflictsAsync(scope, listener.NodeId, cancellationToken).ConfigureAwait(false);
            SourcePcAssignment? assignment = entry?.Value?.Json.Deserialize<SourcePcAssignment>(ContractJson.Options);
            bool pending = await store.HasPendingWriteAsync(scope, listener.NodeId, cancellationToken).ConfigureAwait(false);
            EOutcome? outcome = null;
            if (assignment is not null)
            {
                outcome = (await store.ReadReceiptAsync(assignment.OperationId, cancellationToken).ConfigureAwait(false))?.Outcome;
            }
            if (entry is null || assignment is null || conflicts.Count != 0 || pending || outcome != EOutcome.Succeeded
                || !RestartListenerWindow.Covers(assignment, listener, participants)
                || operation != Guid.Empty && (operation != assignment.OperationId || !string.Equals(version, entry.Version, StringComparison.Ordinal)))
            {
                observations.Add(new { phase = "assignmentPending", milliseconds = elapsed.Elapsed.TotalMilliseconds, peer.DirectoryPath,
                    listener.Id, entry?.Version, assignment?.OperationId, confirmed = assignment?.ConfirmedPeers.Select(item => item.InstanceId),
                    targets = assignment?.Targets.Select(item => item.InstanceId), pending, outcome, conflicts = conflicts.Count });

                return null;
            }
            version = entry.Version;
            operation = assignment.OperationId;
        }
        observations.Add(new { phase = "assignment", milliseconds = elapsed.Elapsed.TotalMilliseconds, owner, listener.Id, version, operation,
            confirmed = participants.Select(item => item.InstanceId) });

        return new(owner, listener.Id, operation);
    }

    /// <summary>表示だけでなく、7DBの共有版・予約・競合集合を確認します。</summary>
    /// <returns>収束した実DBの指紋と容量です。</returns>
    internal async Task<IReadOnlyList<object>> VerifyDatabasesAsync(IReadOnlyList<RestartWorkload.Attempt> attempts, CancellationToken cancellationToken = default)
    {
        List<object> result = [];
        HashSet<string> versions = new(StringComparer.Ordinal);
        foreach (CorePeer peer in Peers)
        {
            ConflictListPage conflicts = await peer.GetAsync<ConflictListPage>("conflicts.list", cancellationToken).ConfigureAwait(false);
            Assert.Empty(conflicts.Entries);
            string path = Path.Combine(peer.DirectoryPath, "state", "state.db");
            SqliteRepository repository = stores[peer];
            string version = await repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false);
            versions.Add(version);
            RepositorySnapshot snapshot = await repository.ReadCurrentStateAsync(cancellationToken).ConfigureAwait(false);
            Assert.Empty(snapshot.PendingOperations ?? []);
            using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using SqliteCommand count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM records WHERE kind='prepared'";
            Assert.Equal(0L, await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            count.CommandText = "SELECT COUNT(*) FROM records WHERE kind='entry' AND scope='cluster:operations' AND json_extract(payload,'$.Value.Json.Reason') IN ('Replication.Preparing','Replication.CommitDecided','Replication.AbortDecided')";
            Assert.Equal(0L, await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            string stateWrite = "internal-data.write";
            foreach (RestartWorkload.Attempt attempt in attempts.Where(item => string.Equals(item.Command.Operation, stateWrite, StringComparison.Ordinal)))
            {
                if (attempt.Reply.Value?.Json.Deserialize<InternalDataWriteResult>(ContractJson.Options)?.Result.PersistenceOutcome == EOutcome.Succeeded)
                {
                    InternalDataWriteRequest request = attempt.Command.Payload!.Json.Deserialize<InternalDataWriteRequest>(ContractJson.Options)!;
                    InternalDataReadResult stored = await peer.GetAsync<InternalDataReadResult>("internal-data.read", request.Target, cancellationToken).ConfigureAwait(false);
                    Assert.True(stored.ConfirmedKnown);
                    Assert.Equal(ContractJson.Hash(request.Value), ContractJson.Hash(stored.ConfirmedValue));
                }
            }
            result.Add(new { path, bytes = new FileInfo(path).Length, version, current = snapshot.Entries.Count, history = snapshot.DeferredHistory?.Count ?? 0 });
        }
        Assert.Single(versions);
        return result;
    }

    /// <summary>失敗時も7つの所有processを全て回収し、DBは再現用に保存します。</summary>
    /// <returns>全子processとそのobserverの終了です。</returns>
    public async ValueTask DisposeAsync()
        => await Task.WhenAll(Peers.Select(peer => ((IAsyncDisposable)peer).DisposeAsync().AsTask())).ConfigureAwait(false);
}
