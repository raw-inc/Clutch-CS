using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;

/// <summary>通信事実から参加状態とCoordinatorを選びます。</summary>
internal sealed class PeerMembership
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, PeerInfo> peers = new(StringComparer.Ordinal);
    private readonly PeerCoordinatorClaims claims = new();
    private readonly HashSet<string> retired = new(StringComparer.Ordinal);
    private readonly ClusterOptions options;
    private readonly TimeProvider clock;
    private readonly Guid instance;
    private volatile bool identityConflict;
    private string? coordinator;
    private string? previousCoordinator;
    private long knownRevision;
    private long localStatusRevision;
    private long remotePresenceRevision;
    private long announcementSequence;
    private long coordinatorRevision;
    private string? revisionCoordinator;
    private Guid revisionInstance;

    /// <summary>実体の参加と復帰を、永続的な既知一覧の変更とは区別して検出します。</summary>
    internal long RemotePresenceRevision => Volatile.Read(ref remotePresenceRevision);

    /// <summary>観測した担当交代を保持し、以前の担当のメモリ値を復活させません。</summary>
    internal long CoordinatorRevision => Volatile.Read(ref coordinatorRevision);

    /// <summary>複製対象と、各実体が通知したCoordinatorを同じ参加状態で照合します。</summary>
    /// <returns>同じ世代のCoordinatorが現在の参加者で再確定できるかどうかです。</returns>
    internal bool CanReconfirm(long revision, IReadOnlyList<PeerInfo> members, IReadOnlyList<PeerInfo> previous)
    {
        using Lock.Scope held = gate.EnterScope();
        return revision == coordinatorRevision && string.Equals(coordinator, options.PeerId, StringComparison.Ordinal)
            && claims.CanReconfirm(peers.Values, instance, options.PeerId, members, previous);
    }

    /// <summary>Core構成完了時に新しい実行値共有への対応を通知します。</summary>
    internal void EnableBufferedRuntime()
    {
        using Lock.Scope held = gate.EnterScope();
        peers[options.PeerId] = peers[options.PeerId] with { BufferedRuntime = true };
    }

    /// <summary>この参加実体の固定識別子です。</summary>
    internal Guid InstanceId => instance;

    /// <summary>内容分岐の確認で識別衝突を解除しません。</summary>
    internal bool IdentityConflict => identityConflict;

    /// <summary>時刻や一時的Ready状態を除く既知集合の変更番号です。</summary>
    public long KnownRevision => Volatile.Read(ref knownRevision);

    /// <summary>参加条件を確認している間に、別の処理が自分の状態を変更したかを判別します。</summary>
    internal long LocalStatusRevision => Volatile.Read(ref localStatusRevision);

    /// <summary>ローカル参加情報を作成します。</summary>
    public PeerMembership(ClusterOptions options, Guid instance, TimeProvider clock)
    {
        this.options = options;
        this.instance = instance;
        this.clock = clock;
        peers.Add(options.PeerId, new PeerInfo(options.PeerId, instance, options.HostId, options.BindAddress, options.Port, EPeerStatus.Joining, options.Priority, null, clock.GetUtcNow(), options.LogPort)
        { ObservationAge = default(Contracts.Observability.ObservationAge) });
    }

    /// <summary>現在のCoordinatorを取得します。</summary>
    public string? Coordinator
    {
        get
        {
            using Lock.Scope held = gate.EnterScope();
            return coordinator;
        }
    }

    /// <summary>分断前の担当です。</summary>
    public string? PreviousCoordinator
    {
        get
        {
            using Lock.Scope held = gate.EnterScope();
            return previousCoordinator;
        }
    }

    /// <summary>不変の参加情報一覧を返します。</summary>
    /// <returns>現在観測できるPeer。</returns>
    public IReadOnlyList<PeerInfo> Snapshot()
    {
        using Lock.Scope held = gate.EnterScope();
        return peers.Values.ToArray();
    }

    /// <summary>状態と通知番号を同じローカルlock内で固定します。</summary>
    /// <returns>送信実体内で単調増加する通知です。</returns>
    internal PeerAnnouncement CreateAnnouncement(string digest)
    {
        using Lock.Scope held = gate.EnterScope();
        return new(peers[options.PeerId], digest, coordinator, previousCoordinator, checked(++announcementSequence));
    }

    /// <summary>保存待機中に後続通知や無通信へ進んだ古い宣言を使用しません。</summary>
    /// <returns>現在も受理済み状態と一致するかです。</returns>
    internal bool IsCurrent(PeerAnnouncement announcement)
    {
        using Lock.Scope held = gate.EnterScope();
        return peers.TryGetValue(announcement.Peer.PeerId, out PeerInfo? peer) && peer.InstanceId == announcement.Peer.InstanceId
            && peer.Status == announcement.Peer.Status && claims.IsCurrent(announcement);
    }

    /// <summary>再起動しても同じ ID では再参加させません。自分が退役済みなら単独運転にも移りません。</summary>
    internal void Retire(string id)
    {
        using Lock.Scope held = gate.EnterScope();
        if (!retired.Add(id))
        {
            return;
        }
        if (string.Equals(id, options.PeerId, StringComparison.Ordinal))
        {
            SetLocal(EPeerStatus.RecoveryOnly);
        }
        else if (peers.Remove(id))
        {
            knownRevision++;
            Elect();
        }
    }

    /// <summary>過去の通常参加を現在の生存として復元しません。</summary>
    public void RestoreKnown(IReadOnlyList<PeerInfo> saved)
    {
        using Lock.Scope held = gate.EnterScope();
        foreach (PeerInfo peer in saved)
        {
            if (!retired.Contains(peer.PeerId) && !string.Equals(peer.PeerId, options.PeerId, StringComparison.Ordinal))
            {
                peers.TryAdd(peer.PeerId, PeerKnownMembers.Retained(peer));
            }
        }
        knownRevision++;
    }

    /// <summary>同一変更番号の既知集合を取得します。</summary>
    /// <returns>永続化する版とPeer一覧です。</returns>
    public (long Revision, PeerInfo[] Peers) ExportKnown()
    {
        using Lock.Scope held = gate.EnterScope();
        return (knownRevision, peers.Values.Where(peer => !string.Equals(peer.PeerId, options.PeerId, StringComparison.Ordinal)).OrderBy(peer => peer.PeerId, StringComparer.Ordinal).Select(PeerKnownMembers.Retained).ToArray());
    }

    /// <summary>確認中の保存失敗や競合を、その前に始まった正常判定で取り消さないようにします。</summary>
    /// <returns>確認を始めたときと同じ状態に、指定した判定を反映できたかどうかです。</returns>
    internal bool TrySetLocal(EPeerStatus status, long observedRevision)
    {
        using Lock.Scope held = gate.EnterScope();
        return observedRevision == localStatusRevision && SetLocal(status) == status;
    }

    /// <summary>必要条件の確認結果をローカル状態へ反映します。</summary>
    /// <param name="status">反映する参加状態です。</param>
    /// <param name="backgroundSync">背景同期の開始時は、競合・参加不能・明示離脱の通知を維持します。</param>
    /// <returns>同名の通知や退役を反映した、この時点での参加状態です。</returns>
    public EPeerStatus SetLocal(EPeerStatus status, bool backgroundSync = false)
    {
        using Lock.Scope held = gate.EnterScope();
        PeerInfo current = peers[options.PeerId];
        if (backgroundSync && current.Status is EPeerStatus.Conflict or EPeerStatus.Unavailable or EPeerStatus.Detached)
        {
            return current.Status;
        }
        if (IdentityConflict && status is not (EPeerStatus.Unavailable or EPeerStatus.Detached))
        {
            status = EPeerStatus.Conflict;
        }
        if (retired.Contains(options.PeerId))
        {
            status = EPeerStatus.RecoveryOnly;
        }
        DateTimeOffset? ready = null;
        if (PeerStatusRules.CanParticipate(status))
        {
            ready = current.ReadySince ?? clock.GetUtcNow();
        }

        // 同じ Unavailable でも、新しい障害が発生していれば改めて回復を確認する必要があります。
        Interlocked.Increment(ref localStatusRevision);
        peers[options.PeerId] = current with { Status = status, ReadySince = ready, LastSeen = clock.GetUtcNow() };
        Elect();
        return status;
    }

    /// <summary>再bindしたローカルサービスの現在の接続先を反映します。</summary>
    public void SetLocalLogPort(int? logPort)
    {
        if (logPort is int port)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, ushort.MaxValue);
        }
        using Lock.Scope held = gate.EnterScope();
        peers[options.PeerId] = peers[options.PeerId] with { LogPort = logPort };
    }

    /// <summary>既知集合の永続変更を増やさず、現在の保存状態を通知します。</summary>
    public void SetLocalPersistenceStatus(PeerPersistenceStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentOutOfRangeException.ThrowIfNegative(status.UnsavedActive);
        ArgumentOutOfRangeException.ThrowIfNegative(status.UnsavedCandidates);
        ArgumentOutOfRangeException.ThrowIfNegative(status.LocalUnconfirmed);
        using Lock.Scope held = gate.EnterScope();
        peers[options.PeerId] = peers[options.PeerId] with { PersistenceStatus = status };
    }

    /// <summary>同じ既知実体の有効な要求・応答も生存として数え、参加状態そのものは昇格しません。</summary>
    internal void ObserveTraffic(string peerId, Guid instanceId)
    {
        using Lock.Scope held = gate.EnterScope();
        if (peers.TryGetValue(peerId, out PeerInfo? peer) && peer.InstanceId == instanceId && instanceId != instance)
        {
            peers[peerId] = peer with { LastSeen = clock.GetUtcNow(), ObservationAge = new(clock) };
        }
    }

    /// <summary>送信元と一致する参加情報だけを記録します。</summary>
    /// <returns>正常な観測として受理したか。</returns>
    public bool Observe(PeerAnnouncement announcement, string address)
    {
        PeerInfo incoming = announcement.Peer;
        if (announcement.Sequence <= 0 || string.IsNullOrWhiteSpace(incoming.PeerId) || string.IsNullOrWhiteSpace(incoming.HostId) || incoming.InstanceId == Guid.Empty
            || !string.Equals(incoming.Address, address, StringComparison.Ordinal) || incoming.Port != options.Port)
        {
            return false;
        }
        using (gate.EnterScope())
        {
            if (retired.Contains(incoming.PeerId) || retired.Contains(options.PeerId))
            {
                return false;
            }
            if (peers.TryGetValue(incoming.PeerId, out PeerInfo? known) && known.InstanceId != incoming.InstanceId && known.Status is not (EPeerStatus.Unavailable or EPeerStatus.Detached))
            {
                // 参加前に既存の同名実体を観測した側は譲ります。既に双方が参加中なら、
                // ReadySinceは別々のPCの日時なので先後を判定できず、自分の通常実行を止めます。
                if (!PeerStatusRules.CanParticipate(known.Status) || (string.Equals(incoming.PeerId, options.PeerId, StringComparison.Ordinal) && PeerStatusRules.CanParticipate(incoming.Status)))
                {
                    peers[incoming.PeerId] = known with { Status = EPeerStatus.Conflict, ReadySince = null };
                    if (string.Equals(incoming.PeerId, options.PeerId, StringComparison.Ordinal))
                    {
                        identityConflict = true;
                    }
                    Elect();
                }
                return false;
            }
            if (string.Equals(incoming.PeerId, options.PeerId, StringComparison.Ordinal))
            {
                return false;
            }
            if (!claims.Observe(announcement))
            {
                return false;
            }
            if (known is null || PeerKnownMembers.Retained(known) != PeerKnownMembers.Retained(incoming))
            {
                knownRevision++;
            }
            if (known is null || known.InstanceId != incoming.InstanceId || known.Status != incoming.Status)
            {
                Interlocked.Increment(ref remotePresenceRevision);
            }
            peers[incoming.PeerId] = incoming with { LastSeen = clock.GetUtcNow(), ObservationAge = new(clock) };
            Elect();
            return true;
        }
    }

    /// <summary>無通信Peerを通常参加から除きます。</summary>
    public void Expire()
    {
        using Lock.Scope held = gate.EnterScope();
        foreach (PeerInfo peer in peers.Values.ToArray())
        {
            // LastSeenは表示用の受信日時です。生存期間は受理した通信からの経過時間で測り、
            // OSの時刻補正や、拒否した重複通知で短縮・延長しません。
            if (peer.InstanceId != instance && peer.Status is not (EPeerStatus.Unavailable or EPeerStatus.Detached)
                && peer.ObservationAge is { } received && options.PeerTimeout < received.Elapsed)
            {
                previousCoordinator ??= coordinator;
                peers[peer.PeerId] = peer with { Status = EPeerStatus.Unavailable, ReadySince = null };
            }
        }
        Elect();
    }

    /// <summary>現在担当を優先し、必要時だけ通常参加開始順で選びます。</summary>
    private void Elect()
    {
        ElectCurrent();
        Guid currentInstance = Guid.Empty;
        if (coordinator is not null && peers.TryGetValue(coordinator, out PeerInfo? current))
        {
            currentInstance = current.InstanceId;
        }
        if (!string.Equals(revisionCoordinator, coordinator, StringComparison.Ordinal) || revisionInstance != currentInstance)
        {
            revisionCoordinator = coordinator;
            revisionInstance = currentInstance;
            Interlocked.Increment(ref coordinatorRevision);
        }
    }

    /// <summary>現在の参加情報と担当宣言でCoordinatorを選びます。</summary>
    private void ElectCurrent()
    {
        claims.ForgetUnavailable(peers);
        PeerInfo[] ready = peers.Values.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).OrderByDescending(peer => peer.Priority).ThenBy(peer => peer.ReadySince).ThenBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
        if (ready.Length == 0)
        {
            coordinator = null;
            return;
        }
        PeerInfo? current = null;
        if (coordinator is not null)
        {
            current = peers.GetValueOrDefault(coordinator);
        }
        if (current is null || !PeerStatusRules.CanParticipate(current.Status) || current.Priority < ready[0].Priority)
        {
            coordinator = ready[0].PeerId;
        }
        coordinator = claims.Resolve(peers, peers[options.PeerId], coordinator, previousCoordinator);
        if (claims.IsAgreed(peers.Values, instance, coordinator))
        {
            previousCoordinator = null;
        }
    }

    /// <summary>競合の隔離だけで同期中の Peer を昇格させたり、明示離脱や停止を取り消したりしません。</summary>
    internal void SetContentConflict(bool isolated)
    {
        using Lock.Scope held = gate.EnterScope();
        EPeerStatus current = peers[options.PeerId].Status;
        if (current is not (EPeerStatus.Detached or EPeerStatus.Unavailable or EPeerStatus.RecoveryOnly))
        {
            SetLocal(isolated && PeerStatusRules.CanParticipate(current) ? EPeerStatus.Degraded
                                                                         : EPeerStatus.Conflict);
        }
    }
}
