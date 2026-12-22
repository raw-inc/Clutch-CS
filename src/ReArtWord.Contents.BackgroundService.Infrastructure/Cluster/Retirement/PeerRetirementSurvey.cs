using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;

/// <summary>通信できる側の参加実体ごとに、対象の最終観測と設定への影響を確認します。</summary>
internal sealed class PeerRetirementSurvey
{
    private static string Kind => "membership.retire.preview";
    private readonly PeerCluster cluster;
    private readonly PeerRetirementImpactReader references;
    private readonly TimeSpan peerTimeout;
    private readonly TimeSpan requestTimeout;

    /// <summary>他の参加者からの確認は読み取りだけで完結します。</summary>
    internal PeerRetirementSurvey(PeerCluster cluster, IDurableRepository repository, ClusterOptions options)
    {
        this.cluster = cluster;
        references = new(cluster, repository);
        peerTimeout = options.PeerTimeout;
        requestTimeout = options.RequestTimeout;
        cluster.RegisterInspection(Kind, async (request, token) =>
        {
            Question question = request.Payload.Json.Deserialize<Question>() ?? throw new InvalidDataException("退役対象がありません。");
            Observation observation = await ObserveAsync(question, token).ConfigureAwait(false);
            return new(EOutcome.Succeeded, NodeValue.FromObject(observation));
        });
    }

    /// <summary>不在の他の Peer は待ちません。現在参加している側で一台でも対象を観測していれば確定しません。</summary>
    /// <returns>操作時に同じ実体と照合するプレビューです。</returns>
    internal async Task<Review> ReadAsync(PeerRetirementTarget target, CancellationToken cancellationToken = default)
    {
        long generation = cluster.CoordinatorRevision;
        PeerInfo[] peers = cluster.GetPeers().ToArray();
        PeerInfo[] members = peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).OrderBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
        PeerInfo? last = peers.SingleOrDefault(peer => string.Equals(peer.PeerId, target.PeerId, StringComparison.Ordinal));
        string[] ids = members.Select(item => item.PeerId).ToArray();
        DateTimeOffset? seen = last?.LastSeen;
        if (seen == DateTimeOffset.MinValue)
        {
            seen = null;
        }
        PeerRetirementPreview preview = new(target, cluster.CoordinatorId, seen, ids, [], null, null);
        string? reason = Problem(target, last, true);
        if (reason is not null || !Agreed(generation, members))
        {
            return new(preview with { Reason = reason ?? "retire.coordinator" }, members, generation, []);
        }
        Question question = new(target, cluster.LocalPeerId, Members(members));
        Observation[] checks = await Task.WhenAll(members.Select(member => InspectAsync(member, question, cancellationToken))).ConfigureAwait(false);
        reason = checks.Select(item => item.Reason).FirstOrDefault(item => item is not null);
        if (reason is null && !Agreed(generation, members))
        {
            reason = "retire.changed";
        }
        string? confirmation = null;
        if (reason is null)
        {
            // 時刻の大小ではなく、同じ観測者・起動実体での観測内容の一致だけを確認します。
            confirmation = ContractJson.Hash(new { question, generation, checks });
        }
        return new(preview with { Impacts = checks.SelectMany(item => item.Impacts).ToArray(), Confirmation = confirmation, Reason = reason }, members, generation, checks.Select(item => item.LastSeen).ToArray());
    }

    /// <summary>準備後の再確認では、退役操作自身の予約を影響一覧に含めず、生存と参加実体だけを再照合します。</summary>
    /// <returns>確認中の代表交代や、対象が再び現れた場合は false です。</returns>
    internal async Task<bool> StillAbsentAsync(Review review, CancellationToken cancellationToken = default)
    {
        Question question = new(review.Preview.Target, cluster.LocalPeerId, Members(review.Members), true);
        Observation[] checks = await Task.WhenAll(review.Members.Select(member => InspectAsync(member, question, cancellationToken))).ConfigureAwait(false);
        return checks.All(check => check.Reason is null) && review.Observations.SequenceEqual(checks.Select(item => item.LastSeen))
            && Agreed(review.Generation, review.Members);
    }

    /// <summary>参加者と Coordinator の合意を確認し、同期・参加途中を不在と取り違えません。</summary>
    /// <returns>代表と参加者の組が現在も有効なら true です。</returns>
    private bool Agreed(long generation, PeerInfo[] members)
        => !cluster.IsDetached && cluster.CanReconfirm(generation, members, []) && !cluster.GetPeers().Any(peer => peer.Status is EPeerStatus.Joining or EPeerStatus.Syncing or EPeerStatus.Conflict);

    /// <summary>各実体を固定して照会し、未対応版や無応答を不在の証明に使いません。</summary>
    /// <returns>その実体が確認した結果です。</returns>
    private async Task<Observation> InspectAsync(PeerInfo member, Question question, CancellationToken cancellationToken = default)
    {
        if (member.InstanceId == cluster.LocalInstanceId)
        {
            return await ObserveAsync(question, cancellationToken).ConfigureAwait(false);
        }
        ClusterRequest request = ClusterRequest.Start(Kind, member.PeerId, member.InstanceId, requestTimeout, NodeValue.FromObject(question));
        ClusterResponse response = await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Outcome == EOutcome.Succeeded && response.Value?.Json.Deserialize<Observation>() is { } result)
        {
            return result;
        }
        return new(null, [], "retire.unconfirmed");
    }

    /// <summary>疎通できる参加者は同じ集合を見ている必要があります。古い画面での確定には使えません。</summary>
    /// <returns>対象と結び付く情報だけを返し、設定本文を別の PC に渡しません。</returns>
    private async Task<Observation> ObserveAsync(Question question, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PeerInfo> peers = cluster.GetPeers();
        PeerInfo? local = peers.SingleOrDefault(peer => string.Equals(peer.PeerId, question.Target.PeerId, StringComparison.Ordinal));
        string? reason = Problem(question.Target, local, false);
        if (reason is null && (!string.Equals(cluster.CoordinatorId, question.Coordinator, StringComparison.Ordinal)
            || !string.Equals(question.Membership, Members(peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status))), StringComparison.Ordinal)))
        {
            reason = "retire.changed";
        }
        PeerRetirementImpact[] impacts = [];
        if (reason is null && !question.OnlyPresence)
        {
            impacts = await references.ReadAsync(question.Target, cancellationToken).ConfigureAwait(false);
        }
        return new(local?.LastSeen, impacts, reason);
    }

    /// <summary>明示離脱と、稼働しているものの保存先が利用できない Peer は退役対象にしません。</summary>
    /// <returns>退役を拒否する理由です。別の参加者が対象を一度も観測していない場合は不一致にしません。</returns>
    private string? Problem(PeerRetirementTarget target, PeerInfo? last, bool required)
    {
        if (target.InstanceId == Guid.Empty || string.IsNullOrWhiteSpace(target.HostId) || string.IsNullOrWhiteSpace(target.PeerId)
            || !string.Equals(target.ClusterId, cluster.LocalClusterId, StringComparison.Ordinal)
            || string.Equals(target.PeerId, cluster.LocalPeerId, StringComparison.Ordinal) || cluster.IsRetired(target.PeerId))
        {
            return "retire.invalid";
        }
        if (last is null && !required)
        {
            return null;
        }
        if (last is null || last.InstanceId != target.InstanceId || !string.Equals(last.HostId, target.HostId, StringComparison.Ordinal))
        {
            return "retire.changed";
        }
        if (last.Status != EPeerStatus.Unavailable || last.ObservationAge?.Elapsed <= peerTimeout)
        {
            return "retire.online";
        }
        return null;
    }

    /// <summary>受信時刻や通常の負荷変動を含めず、参加実体の組だけを比較します。</summary>
    /// <returns>順序によらない構成識別子です。</returns>
    private static string Members(IEnumerable<PeerInfo> peers)
        => ContractJson.Hash(peers.OrderBy(item => item.PeerId, StringComparer.Ordinal).Select(item => new { item.PeerId, item.HostId, item.InstanceId }).ToArray());

    /// <summary>操作者が確認する内容と、保存先に使う参加実体を同じ巡回で取得します。</summary>
    internal sealed record Review(PeerRetirementPreview Preview, PeerInfo[] Members, long Generation, DateTimeOffset?[] Observations);

    /// <summary>自分の観測と照合する対象と参加構成です。</summary>
    private sealed record Question(PeerRetirementTarget Target, string Coordinator, string Membership, bool OnlyPresence = false);

    /// <summary>一台で確認した通信状態と影響範囲です。</summary>
    private sealed record Observation(DateTimeOffset? LastSeen, PeerRetirementImpact[] Impacts, string? Reason);
}
