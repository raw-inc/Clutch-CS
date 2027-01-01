using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Synchronization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Streams;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Cluster;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;

/// <summary>実状態同期、明示対象配送と参加管理を接続します。</summary>
public sealed class PeerCluster : IPeerDirectory, IRemoteNodeDispatcher, IAsyncDisposable
{
    private readonly ClusterOptions options;
    private readonly IDurableRepository repository;
    private readonly TimeProvider clock;
    private readonly PeerMembership membership;
    private readonly PeerHostGroups hostGroups = new();
    private readonly PeerRetirementLedger retirement;
    private readonly RequestExecutor executor;
    private readonly PeerRuntimeCapabilities runtimeCapabilities;
    private readonly UdpTransport transport;
    private readonly ClusterReplication replication;
    private readonly TransientChannel transient;
    private readonly HistoryRetentionPeerGate retention;
    private readonly CancellationTokenSource stopping = new();
    private readonly SyncParticipation participation;
    private readonly Lazy<Task> heartbeat;
    private readonly PeerRecovery recovery;
    private readonly RepositorySynchronization repositorySync;
    private readonly PeerRequestStream requestStream;
    private readonly PeerInbox inbox;

    /// <summary>現在処理している管理要求を実際に受信した送信元です。</summary>
    public string? ManagementSourceAddress => inbox.Address;

    /// <summary>必要な通信設定と実保存先を接続します。</summary>
    public PeerCluster(ClusterOptions options, IDurableRepository repository, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(repository);
        RepositorySynchronization.ValidateOptions(options);
        this.options = options;
        this.repository = repository;
        clock = timeProvider ?? TimeProvider.System;
        membership = new PeerMembership(options, Guid.NewGuid(), clock);
        executor = new RequestExecutor(repository, options.PeerId, clock);
        AdmissionClock = new(LocalInstanceId, clock);
        RequestClocks = new(clock);
        RegisterInspection(RequestClockSnapshot.Capability, (_, _) => Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(AdmissionClock.Capture()))));
        runtimeCapabilities = new(this);
        transport = new UdpTransport(new DatagramTransportOptions(options.PeerId, options.BindAddress, options.BroadcastAddress, options.Port, options.Id)
        { RequestTimeout = options.RequestTimeout, MaximumMessageBytes = options.MaximumMessageBytes }, LocalInstanceId, clock);
        retirement = new(this, membership, repository, options.RequestTimeout);
        recovery = new PeerRecovery(options, repository, membership, token => PeerStartupDiscovery.ListenAsync(options, membership, transport, token));
        replication = ClusterReplication.Create(this, repository, options.MaximumMessageBytes, clock);
        Retirements = new(this, repository, retirement, replication, options);
        transient = new TransientChannel(LocalPeerId, LocalInstanceId, (body, token) => transport.SendAsync(CreateMessage("transient", null, body), token), () => recovery.Detached);
        retention = new(this, clock, options.PeerTimeout);
        heartbeat = new Lazy<Task>(() => Task.WhenAll(HeartbeatAsync(stopping.Token), replication.Settlements.RunAsync(stopping.Token)));
        repositorySync = new(this, repository, options, clock, () => new(transport.InterfaceId, options.BindAddress), stopping.Token);
        participation = new(this, membership, recovery, repositorySync, repository);
        inbox = new(this, membership, recovery, retirement, runtimeCapabilities, transient, participation, transport, ReceiveRequestAsync, stopping.Token);
        requestStream = new(this, () => new(transport.InterfaceId, options.BindAddress), options,
            (message, token) => IncomingClusterRequests.ReceiveAsync(message.Kind, message.Body, executor, LocalInstanceId, AdmissionClock,
                (request, inner) => ExecuteLocalAsync(request, false, inner), replication, token),
            (message, token) => transport.RequestAsync(message, message.TargetInstanceId!.Value, token));
    }

    /// <summary>明示的な退役の影響確認、確定、結果照会です。</summary>
    public PeerRetirementService Retirements
    {
        get;
    }

    /// <summary>現在のクラスタで明示的に退役した ID です。未通信期間からは推定しません。</summary>
    /// <returns>このクラスタで退役済みなら true です。</returns>
    public bool IsRetired(string peerId) => retirement.Contains(peerId);

    /// <summary>ローカルPeer識別子です。</summary>
    public string LocalPeerId => options.PeerId;

    /// <summary>このPeerが所有する一つのクラスタです。</summary>
    public string LocalClusterId => options.Id;

    /// <summary>共有状態の同期を確認できない最新の理由コードです。</summary>
    public string? SynchronizationProblem => retirement.Contains(LocalPeerId) ? "Membership.Retired"
                                                                              : replication.RecoveryProblem ?? repositorySync.Problem;

    /// <summary>Readyを維持したまま行う背景履歴の取得状態です。</summary>
    public HistorySynchronizationStatus? HistorySynchronization => repositorySync.HistoryStatus;

    /// <summary>再同期を確認できるまで残している、相手の実体ごとの未確認理由です。</summary>
    public IReadOnlyList<PeerSynchronizationFailure> SynchronizationFailures => repositorySync.Failures;

    /// <summary>取込み後に全候補を確認できた場合だけ、競合の影響範囲を判定します。</summary>
    internal void MarkSynchronizationConflict(IReadOnlyList<DurableEntry>? candidates = null) => recovery.MarkSynchronizationConflict(candidates);

    /// <summary>専用管理受付を構成した場合だけ通常参加外の管理操作を許します。</summary>
    internal bool ManagementRequestsEnabled
    {
        get; set;
    }

    /// <summary>今回の起動実体です。</summary>
    public Guid LocalInstanceId => membership.InstanceId;

    /// <summary>このCoreプロセスの経過時間を基準に、受信した要求の受付期限を検証します。</summary>
    public RequestAdmissionClock AdmissionClock
    {
        get;
    }

    /// <summary>履歴の整理にだけ使う、日時補正やPeerの離脱で急に先へ進まない基準です。</summary>
    public HistoryRetentionPeerGate Retention => retention;

    /// <summary>送信先Coreごとに時計の照会結果を保持し、送信する要求の期限を換算します。</summary>
    internal RequestClockClient RequestClocks
    {
        get;
    }

    /// <summary>現在通常参加しているCoordinatorです。</summary>
    public string? CoordinatorId => membership.Coordinator;

    /// <summary>実process/resource/interfaceの追加Ready確認を行います。</summary>
    public Func<CancellationToken, ValueTask<bool>>? ReadinessCheck
    {
        get => recovery.ReadinessCheck;
        set => recovery.ReadinessCheck = token => transport.CheckReadyAsync(value, token);
    }

    /// <summary>ノードの具体実行を登録します。</summary>
    public Func<RemoteExecutionRequest, CancellationToken, Task<NodeResult>>? RemoteExecutionHandler
    {
        get => executor.RemoteExecutionHandler;
        set => executor.RemoteExecutionHandler = value;
    }

    /// <summary>実行経路から分離した記録の有限待機量と保存問題です。</summary>
    public object RuntimeStatistics => executor.RuntimeStatistics;

    /// <summary>TCP経路で共通受付へ渡した要求数です。</summary>
    internal long StreamRequestsReceived => requestStream.ReceivedCount;

    /// <summary>配送先実体を検証した通常通信を生存確認へ反映します。</summary>
    internal void ObserveTraffic(string peerId, Guid instanceId) => membership.ObserveTraffic(peerId, instanceId);

    /// <summary>観測したCoordinator交代のローカル世代です。</summary>
    internal long CoordinatorRevision => membership.CoordinatorRevision;

    /// <summary>前回の参加者の復帰と、現在の担当決定権を照合します。</summary>
    /// <returns>固定した参加実体が自分をCoordinatorとして確認しているかです。</returns>
    internal bool CanReconfirm(long revision, IReadOnlyList<PeerInfo> members, IReadOnlyList<PeerInfo> previous) => membership.CanReconfirm(revision, members, previous);

    /// <summary>実行値共有の処理登録後にだけ対応を通知します。</summary>
    internal void EnableBufferedRuntime() => runtimeCapabilities.Enable(membership);

    /// <summary>既にローカル配信した所有事象の遠隔転送です。</summary>
    /// <returns>重複するローカル配信を伴わない一回の送信です。</returns>
    internal Task PublishRemoteTransientAsync(string kind, NodeValue value, CancellationToken cancellationToken = default) => transient.PublishRemoteAsync(kind, value, cancellationToken);

    /// <summary>実行中の値操作を、起動実体内の重複抑止と非同期記録へ接続します。</summary>
    public void RegisterRuntimeHandler(string kind, Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> handler) => executor.RegisterRuntime(kind, handler);

    /// <summary>長い待機を受信接続へ保持せず、元の実行結果だけを呼出側に照会させます。</summary>
    internal void RegisterDeferredRuntimeHandler(string kind, Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> handler) => executor.RegisterRuntime(kind, handler, deferRemoteCompletion: true);

    /// <summary>明示離脱中のローカル呼出しに限って許す処理を判定します。</summary>
    public Func<ClusterRequest, bool>? LocalDetachedExecutionAllowed
    {
        get; set;
    }

    /// <summary>現在の参加情報を取得します。</summary>
    /// <returns>参加一覧。</returns>
    public IReadOnlyList<PeerInfo> GetPeers() => membership.Snapshot();

    /// <summary>新規・復帰した実体を以前の購読確認で扱わないための変更番号です。</summary>
    internal long RemotePresenceRevision => membership.RemotePresenceRevision;

    /// <summary>共有設定から反映した平らなGroupを取得します。</summary>
    /// <returns>所属対応。</returns>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetHostGroups() => hostGroups.GetHostGroups();

    /// <summary>共有済み設定のGroupを反映します。</summary>
    public void UpdateHostGroups(IReadOnlyDictionary<string, IReadOnlyList<string>> groups) => hostGroups.UpdateHostGroups(groups);

    /// <summary>ローカル接続先を更新し、次のハートビートから通知します。</summary>
    public void SetLocalLogPort(int? logPort) => membership.SetLocalLogPort(logPort);

    /// <summary>値を含まない保存状態を次の参加通知へ反映します。</summary>
    public void SetLocalPersistenceStatus(PeerPersistenceStatus status) => membership.SetLocalPersistenceStatus(status);

    /// <summary>管理種類を明示登録します。</summary>
    public void RegisterHandler(string kind, Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> handler) => executor.Register(kind, handler);

    /// <summary>呼出側が元結果を照会する処理だけ、遠隔応答と完了待ちを分離します。</summary>
    internal void RegisterDeferredHandler(string kind, Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> handler) => executor.Register(kind, handler, deferRemoteCompletion: true);

    /// <summary>副作用を持たない照会だけを操作記録非生成の経路へ登録します。</summary>
    public void RegisterInspection(string kind, Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> handler) => executor.RegisterInspection(kind, handler);

    /// <summary>確定保存ではないUI通知を登録します。</summary>
    public void RegisterTransientHandler(string kind, Func<string, Guid, NodeValue, CancellationToken, Task> handler) => transient.Register(kind, handler);

    /// <summary>一時UI状態を永続操作記録なしで一度通知します。</summary>
    /// <returns>送信完了。</returns>
    public Task PublishTransientAsync(string kind, NodeValue value, CancellationToken cancellationToken = default) => transient.PublishAsync(kind, value, cancellationToken);

    /// <summary>保存状態を検査して発見・同期を開始します。</summary>
    /// <returns>起動準備の完了。</returns>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await PeerStorageIdentity.InitializeAsync(repository, options, transport, cancellationToken).ConfigureAwait(false);
        await retirement.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await recovery.InitializeAsync(cancellationToken).ConfigureAwait(false);
        participation.Digest = await repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false);
        transport.Received = inbox.ReceiveAsync;
        transport.Start();
        requestStream.Start();
        repositorySync.Start();
        if (heartbeat.Value.IsFaulted)
        {
            throw new InvalidOperationException("参加通知を開始できません。");
        }
    }

    /// <summary>人の明示離脱を再起動後も維持します。</summary>
    /// <returns>保存結果。</returns>
    public Task DetachAsync(CancellationToken cancellationToken = default) => recovery.DetachAsync(cancellationToken);

    /// <summary>再同期を経由して通常参加を要求します。</summary>
    /// <returns>再参加開始。</returns>
    public Task RejoinAsync(CancellationToken cancellationToken = default) => recovery.RejoinAsync(cancellationToken);

    /// <summary>一時的な利用不能とは独立した、明示離脱の保持状態です。</summary>
    public bool IsDetached => recovery.Detached && !retirement.Contains(LocalPeerId);

    /// <summary>参加前の競合検査と、稼働中に取り込んだ候補の依存範囲を判定する処理を登録します。</summary>
    public void SetConflictReadinessCheck(Func<CancellationToken, ValueTask<bool>> check, Func<IReadOnlyList<DurableEntry>, bool>? isolate = null) => (recovery.ConflictReadinessCheck, recovery.IsolateImportedConflicts) = (check, isolate);

    /// <summary>明示解消後も通常のローカル準備を確認して参加状態を再評価します。</summary>
    /// <returns>参加再確認です。</returns>
    public Task RefreshParticipationAsync(CancellationToken cancellationToken = default) => recovery.BecomeReadyAsync(cancellationToken);

    /// <summary>ノード実行を共通永続操作記録経路へ送ります。</summary>
    /// <returns>実処理または確認不能結果。</returns>
    public Task<NodeResult> ExecuteAsync(RemoteExecutionRequest request, CancellationToken cancellationToken = default) => RemoteNodeCompletion.ExecuteAsync(this, request, cancellationToken);

    /// <summary>要求本体を実行せず、現在の永続結果だけを照会します。</summary>
    /// <returns>現在実行中か、完了結果または確認不能理由。</returns>
    public Task<ClusterRequestStatus> QueryRequestAsync(ClusterRequest request, CancellationToken cancellationToken = default) => RemoteNodeCompletion.QueryAsync(this, executor, request, cancellationToken);

    /// <summary>対象実体へ要求を配送します。</summary>
    /// <returns>確認結果。</returns>
    public Task<ClusterResponse> RequestAsync(ClusterRequest request, CancellationToken cancellationToken = default) => RemoteNodeCompletion.SendAsync(this, request, (command, token) => ExecuteLocalAsync(command, true, token), "request", cancellationToken);

    /// <summary>登録された読取り専用照会を固定実体へ配送します。</summary>
    /// <returns>履歴を作らない照会結果。</returns>
    public Task<ClusterResponse> InspectAsync(ClusterRequest request, CancellationToken cancellationToken = default) => RemoteNodeCompletion.SendAsync(this, request, (command, token) => executor.InspectAsync(command, LocalInstanceId, token), "inspect", cancellationToken);

    /// <summary>固定Ready集合に共有保存します。</summary>
    /// <returns>全対象の永続確認結果。</returns>
    public ValueTask<DurableReceipt> ReplicateAsync(Guid operationId, IReadOnlyList<DurableMutation> mutations, CancellationToken cancellationToken = default) => replication.ReplicateAsync(operationId, mutations, cancellationToken);

    /// <summary>上位操作開始時の固定集合を保存の確認先へ引き継ぎます。</summary>
    /// <returns>全固定対象の永続保存結果です。</returns>
    public ValueTask<DurableReceipt> ReplicateFixedAsync(Guid operationId, IReadOnlyList<DurableMutation> mutations, IReadOnlyList<PeerInfo> members, CancellationToken cancellationToken = default) => replication.ReplicateFixedAsync(operationId, mutations, members, cancellationToken);

    /// <summary>共有操作の結果を照会します。</summary>
    /// <returns>確認済み操作結果。</returns>
    public ValueTask<DurableReceipt?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken = default) => replication.GetOperationAsync(operationId, cancellationToken);

    /// <summary>元の確認対象から永続結果だけを明示再照会します。</summary>
    /// <returns>元操作の再確認結果。</returns>
    public ValueTask<DurableReceipt?> ConfirmReplicationAsync(Guid operationId, IReadOnlyList<PeerInfo> originalMembers, CancellationToken cancellationToken = default) => replication.ConfirmAsync(operationId, originalMembers, cancellationToken);

    /// <summary>複製元で確認できる保存の中止判断です。</summary>
    internal ReplicationAbort ReplicationAbort => replication.Abort;

    /// <summary>保存・実行要求をTCPへ送り、未配送または未対応の場合だけ従来UDPへ戻します。</summary>
    /// <returns>対象実体からの応答。</returns>
    internal Task<WireMessage?> ExchangeAsync(string kind, string peerId, Guid instanceId, JsonElement body, CancellationToken cancellationToken = default) => requestStream.ExchangeAsync(CreateMessage(kind, peerId, body) with { TargetInstanceId = instanceId }, cancellationToken);

    /// <summary>配送封筒を構築します。</summary>
    /// <returns>今回のメッセージ。</returns>
    private WireMessage CreateMessage(string kind, string? target, JsonElement body) => new(Guid.NewGuid(), options.Id, LocalPeerId, LocalInstanceId, kind, target, null, body);

    /// <summary>開始前に対象・期限・通常参加を確認します。</summary>
    /// <returns>操作記録を経由した結果。</returns>
    private Task<ClusterResponse> ExecuteLocalAsync(ClusterRequest request, bool localCaller, CancellationToken cancellationToken = default) => executor.ExecutePeerAsync(request, GetPeers().Single(peer => peer.InstanceId == LocalInstanceId).Status, LocalInstanceId, localCaller,
            LocalDetachedExecutionAllowed, ManagementRequestsEnabled, cancellationToken);

    /// <summary>参加確認を通過したメッセージを同期・通常要求に振り分けます。</summary>
    /// <returns>要求に対応する応答本文です。</returns>
    private Task<JsonElement> ReceiveRequestAsync(WireMessage message, CancellationToken cancellationToken = default)
        => RepositorySynchronization.Handles(message.Kind) ? repositorySync.ReceiveAsync(message, cancellationToken)
                                                           : IncomingClusterRequests.ReceiveAsync(message.Kind, message.Body, executor, LocalInstanceId, AdmissionClock,
                                                              (request, token) => ExecuteLocalAsync(request, false, token), replication, cancellationToken);

    /// <summary>期限検査と実状態の通知を続けます。参加者の発見猶予は日時補正で満了させず、起動後の経過時間で測ります。</summary>
    /// <returns>停止までの監視。</returns>
    private Task HeartbeatAsync(CancellationToken cancellationToken = default)
    {
        long started = clock.GetTimestamp();
        return PeerHeartbeat.RunAsync(options.HeartbeatInterval, clock, token => Task.WhenAll(RefreshHeartbeatAsync(started, token), Retention.PublishAsync(token)),
            token => retirement.AnnounceAsync(transport, CreateMessage("hello", null, JsonSerializer.SerializeToElement(membership.CreateAnnouncement(participation.Digest))), options.Port, token),
            () => membership.SetLocal(EPeerStatus.Unavailable), cancellationToken);
    }

    /// <summary>現在の必要条件と共有版を確認し、失敗時の通知判断は周期処理へ返します。</summary>
    /// <returns>この一巡の状態確認です。</returns>
    private async Task RefreshHeartbeatAsync(long started, CancellationToken cancellationToken = default)
    {
        transport.ValidateBinding();
        await retirement.RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (retirement.Contains(LocalPeerId))
        {
            return;
        }
        membership.Expire();
        await replication.RecoverAsync(cancellationToken).ConfigureAwait(false);
        await repositorySync.CleanupAsync(cancellationToken).ConfigureAwait(false);
        if (options.PeerTimeout <= clock.GetElapsedTime(started))
        {
            await recovery.RecoverAloneAsync(cancellationToken).ConfigureAwait(false);
        }
        await recovery.CheckAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        participation.Digest = await repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>通信停止を待ちます。</summary>
    /// <returns>終了確認。</returns>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        membership.SetLocal(EPeerStatus.Unavailable);
        await stopping.CancelAsync().ConfigureAwait(false);
        if (heartbeat.IsValueCreated)
        {
            await heartbeat.Value.ConfigureAwait(false);
        }
        await transport.StopAsync(cancellationToken).ConfigureAwait(false);
        await requestStream.StopAsync(cancellationToken).ConfigureAwait(false);
        await executor.DrainAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>所有する通信資源を解放します。</summary>
    /// <returns>解放完了。</returns>
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await ((IAsyncDisposable)transport).DisposeAsync().ConfigureAwait(false);
        await ((IAsyncDisposable)requestStream).DisposeAsync().ConfigureAwait(false);
        await ((IAsyncDisposable)repositorySync).DisposeAsync().ConfigureAwait(false);
        recovery.Dispose();
        replication.Dispose();
        participation.Dispose();
        stopping.Dispose();
    }
}
