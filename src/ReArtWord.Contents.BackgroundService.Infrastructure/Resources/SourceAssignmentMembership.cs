using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Runtime.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Targets;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

/// <summary>待ち受けの候補と保存先を同じ参加情報から決め、選択中の交代を検出します。</summary>
internal sealed class SourceAssignmentMembership
{
    private readonly PeerCluster cluster;

    /// <summary>非同期の照会に入る前に Coordinator の世代と参加実体を固定します。</summary>
    internal SourceAssignmentMembership(PeerCluster cluster)
    {
        this.cluster = cluster;
        CoordinatorRevision = cluster.CoordinatorRevision;
        Peers = cluster.GetPeers();
        PeerInfo local = Peers.Single(peer => peer.InstanceId == cluster.LocalInstanceId && string.Equals(peer.PeerId, cluster.LocalPeerId, StringComparison.Ordinal));
        Detached = local.Status == EPeerStatus.Detached;
        Owner = Detached || string.Equals(cluster.CoordinatorId, cluster.LocalPeerId, StringComparison.Ordinal);
        Members = Detached ? [local]
                           : Peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).ToArray();
    }

    /// <summary>停止中の候補も含む PC 選択用の一覧です。</summary>
    internal IReadOnlyList<PeerInfo> Peers
    {
        get;
    }

    /// <summary>この巡回で担当を保存する際の確認先です。</summary>
    internal PeerInfo[] Members
    {
        get;
    }

    internal bool Detached
    {
        get;
    }

    internal bool Owner
    {
        get;
    }

    /// <summary>同じ Coordinator が再選出された場合も、交代前の選択と区別します。</summary>
    internal long CoordinatorRevision
    {
        get;
    }

    /// <summary>通常の生存通知ではなく、担当を決める条件が変わったときだけ選択をやり直します。</summary>
    /// <returns>選択した時点の担当権と参加実体が維持されているかどうかです。</returns>
    internal bool IsCurrent()
    {
        if (Detached)
        {
            return cluster.IsDetached && CoordinatorRevision == cluster.CoordinatorRevision;
        }
        return !cluster.IsDetached && Matches(cluster.GetPeers()) && CoordinatorRevision == cluster.CoordinatorRevision;
    }

    /// <summary>通常の入力受付では、候補や確定履歴を調べ直さずに参加時の一覧と比較します。</summary>
    /// <returns>選択に関係する変更がなければ true を返します。</returns>
    private bool Matches(IReadOnlyList<PeerInfo> current)
    {
        if (current.Count != Peers.Count)
        {
            return false;
        }
        for (int index = 0; index < current.Count; index++)
        {
            PeerInfo peer = current[index], previous = Peers[index];
            if (!SameInstance(previous, peer) || previous.Priority != peer.Priority || previous.ReadySince != peer.ReadySince
                || previous.Status != peer.Status && !(PeerStatusRules.CanParticipate(previous.Status) && PeerStatusRules.CanParticipate(peer.Status)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>担当の確認後、次の巡回を待たずに設定が再反映されたり入力が届いたりすることがあります。</summary>
    /// <returns>現在も開始できる対象だけを返します。分断先で別の担当が生じ得る場合は保留します。</returns>
    internal IReadOnlyList<PeerInfo>? CurrentTargets(SourcePcAssignment assignment, EPcExecutionMode mode, IReadOnlyList<PcSelection> choices)
    {
        IReadOnlyList<PeerInfo> current = cluster.GetPeers();
        if (Matches(current) && (mode == EPcExecutionMode.One || Detached))
        {
            return assignment.Targets;
        }
        bool detached = current.Any(peer => peer.InstanceId == cluster.LocalInstanceId && peer.Status == EPeerStatus.Detached);
        if (detached != Detached || !detached && !Covers(assignment, mode, choices, current))
        {
            return null;
        }
        if (detached || mode == EPcExecutionMode.One)
        {
            return assignment.Targets;
        }
        return assignment.Targets.Where(target => current.Any(peer => PeerStatusRules.CanParticipate(peer.Status) && SameInstance(peer, target))).ToArray();
    }

    /// <summary>明示離脱中は自分だけで決め、通常時は固定した全参加者の Coordinator 宣言を確認します。</summary>
    /// <returns>この巡回の選択をそのまま確定できる場合に true を返します。</returns>
    internal bool CanAssign(IReadOnlyList<PeerInfo> previous)
        => Owner && IsCurrent() && (Detached || cluster.CanReconfirm(CoordinatorRevision, Members, previous));

    /// <summary>低負荷で選んだ PC が引き続き担当できる場合、再確認のために負荷を比較し直すことはしません。</summary>
    /// <returns>今回の参加情報に基づく待ち受け先と、選択に使った測定値です。</returns>
    internal TargetResolution SelectTargets(IReadOnlyList<PcSelection> choices, EPcExecutionMode mode, SourcePcAssignment? saved,
        IReadOnlyDictionary<string, ResourceSample> samples, DateTimeOffset now){
        if (saved is null || !choices.Any(UsesResource) || !ContainsTargets(Members, saved.Targets)
            || saved.ConfirmedPeers is null || !ContainsTargets(saved.ConfirmedPeers, saved.Targets))
        {
            return new PcSelectionResolver(Peers, samples, now, cluster.LocalInstanceId).Resolve(choices, mode);
        }
        if (mode == EPcExecutionMode.One)
        {
            return new(EExecutionScope.One, saved.Targets, Selection: saved.Decision);
        }
        if (!choices.Any(choice => choice.Lowest is null && Members.Any(peer => MaySelect(choice, peer.HostId)
            && !saved.Targets.Any(target => string.Equals(target.HostId, peer.HostId, StringComparison.Ordinal)))))
        {
            return new(EExecutionScope.All, saved.Targets, Selection: saved.Decision);
        }

        // 全台指定では、低負荷選択とは別に接続された PC 選択も有効です。
        // 前回の担当を残して復帰した PC を加え、同じ Host への重複指定は通常の選択と同様にまとめます。
        PcSelection[] combined = [new(saved.Targets.Select(peer => peer.HostId).ToArray()), .. choices.Where(choice => choice.Lowest is null)];
        TargetResolution resolved = new PcSelectionResolver(Peers, samples, now, cluster.LocalInstanceId).Resolve(combined, mode);
        return resolved with { Selection = resolved.Selection! with { Observations = saved.Decision.Observations } };
    }

    /// <summary>選択後に新しい候補が加わった場合、以前の担当がそのまま使えるかを判断します。</summary>
    /// <returns>現在の参加者にも通用する担当であれば true を返します。</returns>
    internal bool Covers(SourcePcAssignment assignment, EPcExecutionMode mode, IReadOnlyList<PcSelection> choices)
        => Detached || Covers(assignment, mode, choices, Members);

    /// <summary>分断中の成功は、その時点で操作を共有した実体だけの確認です。</summary>
    /// <returns>同じ入力を別の PC でも引き受け得る場合は、その実体も確認に参加していることを要求します。</returns>
    internal static bool Covers(SourcePcAssignment assignment, EPcExecutionMode mode, IReadOnlyList<PcSelection> choices, IReadOnlyList<PeerInfo> peers)
    {
        if (mode == EPcExecutionMode.One && (assignment.Targets.Count != 1 || !peers.Any(peer => PeerStatusRules.CanParticipate(peer.Status) && SameInstance(peer, assignment.Targets[0])))
            || assignment.ConfirmedPeers is not { Count: not 0 }
            || !ContainsTargets(assignment.ConfirmedPeers, assignment.Targets))
        {
            return false;
        }

        // 全台で個別に待ち受ける場合、新しい PC の参加を理由に別の PC の受信を止めません。
        // 最低負荷の選択は比較対象が増えると一台の担当が分かれ得るため、比較対象全体で確認します。
        bool independent = mode == EPcExecutionMode.All && !choices.Any(UsesResource);
        foreach (PeerInfo peer in peers)
        {
            if (!PeerStatusRules.CanParticipate(peer.Status) || assignment.ConfirmedPeers.Any(member => SameInstance(member, peer)))
            {
                continue;
            }
            if (independent ? assignment.Targets.Any(target => string.Equals(target.HostId, peer.HostId, StringComparison.Ordinal)
                                && peers.Any(active => PeerStatusRules.CanParticipate(active.Status) && SameInstance(active, target)))
                            : choices.Any(choice => MaySelect(choice, peer.HostId)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Peer 名だけでなく、Host と起動実体まで一致する対象に限定します。</summary>
    /// <returns>すべての担当が確認先に含まれているかどうかです。</returns>
    internal static bool ContainsTargets(IReadOnlyList<PeerInfo> members, IReadOnlyList<PeerInfo> targets)
        => targets.All(target => members.Any(member => SameInstance(member, target)));

    /// <summary>同じ Peer 名で再起動した実体は別の候補です。</summary>
    /// <returns>同じ PC で動作中の同一実体かどうかです。</returns>
    internal static bool SameInstance(PeerInfo left, PeerInfo right) => left is not null && right is not null && left.InstanceId == right.InstanceId
        && string.Equals(left.PeerId, right.PeerId, StringComparison.Ordinal) && string.Equals(left.HostId, right.HostId, StringComparison.Ordinal);

    /// <summary>前回の測定で選ばれなかった PC も、分断先で選ばれる可能性があります。</summary>
    /// <returns>設定上の候補になり得るかどうかです。</returns>
    private static bool MaySelect(PcSelection selection, string host)
        => selection.AllHosts || selection.HostIds?.Contains(host, StringComparer.Ordinal) == true
            || selection.Lowest is not null && (selection.Within is null || selection.Within.Any(item => MaySelect(item, host)));

    /// <summary>入れ子の比較対象も含めて、リソースで選ぶ条件を調べます。</summary>
    /// <returns>測定値が選択に影響するかどうかです。</returns>
    internal static bool UsesResource(PcSelection selection) => selection.Lowest is not null || selection.Within?.Any(UsesResource) == true;
}
