using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Conflicts;

/// <summary>再合流後の自動解消だけを対象に、候補の到着と前回の中止を確認します。</summary>
internal sealed class AutomaticConflictAttempts(PeerCluster cluster, IDurableRepository repository, InactiveSourceConflict inactive)
{
    internal static string Kind => "conflict.automatic.check";

    /// <summary>無効な入力の古い担当は削除版にまとめます。通常の設定変更は手動解消と同じ検証に渡します。</summary>
    /// <returns>元の候補のまま全参加者に提案できる場合だけ、解消要求を返します。</returns>
    internal async Task<ConflictResolveRequest?> MergeAsync(IReadOnlyList<DurableEntry> candidates, SourceAssignmentMembership view, CancellationToken cancellationToken = default)
    {
        StateConflict conflict = ConflictInspection.Describe(candidates);
        if (inactive.Find(conflict) is { } plan)
        {
            await RetireAsync(candidates, conflict, plan, view, cancellationToken).ConfigureAwait(false);
            return null;
        }
        (bool safe, NodeValue? value) = await ConflictAutoMerge.CreateAsync(candidates, repository, cancellationToken).ConfigureAwait(false);
        if (!safe)
        {
            return null;
        }
        string[] versions = candidates.Select(entry => entry.Version).Order(StringComparer.Ordinal).ToArray();
        string identity = ContractJson.Hash(new { conflict.Id, versions, value });
        Guid root = await DerivedRootIdentity.CreateAsync(repository, candidates, identity, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DurableMutation>? changes = await ConflictResolutionChanges.CreateAsync(conflict, value, versions, repository, cluster, cancellationToken).ConfigureAwait(false);
        if (changes is null || await SelectAsync(root, changes, view, null, cancellationToken).ConfigureAwait(false) is not { } operation)
        {
            return null;
        }
        DurableEntry? selected = candidates.FirstOrDefault(entry => string.Equals(ContractJson.Hash(entry.Value), ContractJson.Hash(value), StringComparison.Ordinal));
        return new(operation, conflict.Id, versions, selected?.Version, value, selected is null);
    }

    /// <summary>反映版や選択条件が照会中に変わった場合は、古い条件のまま担当を削除しません。</summary>
    /// <returns>待ち受けは開始せず、現在の全候補を親とする削除版だけを共有します。</returns>
    private async Task RetireAsync(IReadOnlyList<DurableEntry> candidates, StateConflict conflict, CompiledWorkflow plan, SourceAssignmentMembership view,
        CancellationToken cancellationToken = default){
        if (!view.CanAssign([]) || await inactive.CheckAsync(conflict, plan, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }
        string[] versions = conflict.Candidates.Select(item => item.Version).Order(StringComparer.Ordinal).ToArray();
        string hash = ContractJson.Hash(new { Kind = "source.retire", conflict.Id, versions, plan.Revision });
        Guid root = await DerivedRootIdentity.CreateAsync(repository, candidates, hash, cancellationToken).ConfigureAwait(false);
        DurableMutation[] changes = [new(conflict.Scope, conflict.Key, null, null, versions)];
        if (await SelectAsync(root, changes, view, plan.Revision, cancellationToken).ConfigureAwait(false) is { } operation
            && await inactive.CheckAsync(conflict, plan, cancellationToken).ConfigureAwait(false) is null
            && view.CanAssign([]) && ReferenceEquals(inactive.Find(conflict), plan))
        {
            await cluster.ReplicateFixedAsync(operation, changes, view.Members, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>元の ID からたどり、全員が未適用で中止したことが分かる試行だけを飛ばします。</summary>
    /// <returns>同じ候補に対して何度照会しても、次の保存が確定するまでは同じ ID です。</returns>
    private async Task<Guid?> SelectAsync(Guid root, IReadOnlyList<DurableMutation> changes, SourceAssignmentMembership view, string? disabledRevision, CancellationToken cancellationToken = default)
    {
        if (!view.Owner || view.Detached || view.Members.Length == 0 || !view.IsCurrent())
        {
            return null;
        }
        DurableMutation change = changes[0];
        Probe check = new(cluster.LocalPeerId, Members(view.Members), change.Scope, change.Key, ContractJson.Hash(change.ResolveVersions), disabledRevision,
            changes.Skip(1).Select(item => new Guard(item.Scope, item.Key, item.ExpectedVersion)).ToArray());
        NodeValue payload = NodeValue.FromObject(check);
        Guid attempt = root;
        while (view.IsCurrent())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EAttempt[] replies = await Task.WhenAll(view.Members.Select(peer => InspectAsync(attempt, peer, payload, cancellationToken))).ConfigureAwait(false);
            if (replies.Contains(EAttempt.Hold) || !view.IsCurrent())
            {
                return null;
            }
            if (!replies.Contains(EAttempt.Aborted))
            {
                // 旧版には照会口がありません。最初の試行は従来の版比較で保護し、中止の裏付けがない再試行はしません。
                bool cannotConfirm = replies.Contains(EAttempt.Participant) || attempt != root && replies.Contains(EAttempt.Unsupported);
                return cannotConfirm ? null
                                     : attempt;
            }
            if (replies.Contains(EAttempt.Unsupported))
            {
                return null;
            }

            // 保存先が異なる Coordinator に交代しても、同じ中止記録からは同じ次の ID を選びます。
            string hash = ContractJson.Hash(new { Kind, Previous = attempt });
            attempt = DerivedOperationIdentity.FromHash(Convert.FromHexString(hash), EDerivedIdFormat.Uuid8);
        }
        return null;
    }

    /// <summary>通常の入力受付とは独立した読取り専用の照会です。タイムアウトで保存を開始しません。</summary>
    /// <returns>応答がなくても他の入力や手動操作には影響しません。</returns>
    private async Task<EAttempt> InspectAsync(Guid id, PeerInfo peer, NodeValue payload, CancellationToken cancellationToken = default)
    {
        ClusterRequest request = ClusterRequest.Start(id, Kind, peer.PeerId, peer.InstanceId, TimeSpan.FromSeconds(30), payload);
        ClusterResponse reply = await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false);
        if (reply.Outcome == EOutcome.Succeeded && reply.Value?.Json.Deserialize<EAttempt>() is { } result && Enum.IsDefined(result))
        {
            return result;
        }
        string unavailable = "Cluster.InspectionTargetUnavailable";
        return reply.Outcome == EOutcome.NotExecuted && string.Equals(reply.Reason, unavailable, StringComparison.Ordinal) ? EAttempt.Unsupported
                                                                                                                           : EAttempt.Hold;
    }

    /// <summary>参加実体と競合中の版だけを照合します。設定値や他の入力の状態は返信しません。</summary>
    /// <returns>前の Coordinator の判断と、保存先一台だけの中止を区別した応答です。</returns>
    internal async Task<ClusterResponse> CheckAsync(ClusterRequest request, CancellationToken cancellationToken = default)
    {
        Probe? probe = request.Payload.Json.Deserialize<Probe>();
        if (probe is null || !string.Equals(cluster.CoordinatorId, probe.Coordinator, StringComparison.Ordinal)
            || !string.Equals(Members(new SourceAssignmentMembership(cluster).Members), probe.Members, StringComparison.Ordinal)
            || !await ReadyAsync(probe, cancellationToken).ConfigureAwait(false))
        {
            return new(EOutcome.NotExecuted);
        }
        DurableReceipt? decision = await cluster.GetOperationAsync(request.Id, cancellationToken).ConfigureAwait(false);
        DurableReceipt? receipt = await repository.ReadReceiptAsync(request.Id, cancellationToken).ConfigureAwait(false);
        EAttempt result = Previous(request.Id, decision, receipt);
        return new(EOutcome.Succeeded, NodeValue.FromObject(result));
    }

    /// <summary>複製の失敗は、準備を中止して全参加者の応答を受け取った後にだけ確定します。</summary>
    /// <returns>失効・準備中・確定済みの操作では別の ID に進みません。</returns>
    private static EAttempt Previous(Guid id, DurableReceipt? decision, DurableReceipt? receipt)
    {
        string aborted = "Persistence.Aborted";
        if (receipt is not null && (receipt.OperationId != id || receipt.Outcome != EOutcome.Failed || !string.Equals(receipt.Reason, aborted, StringComparison.Ordinal)))
        {
            return EAttempt.Hold;
        }
        if (decision is null)
        {
            return receipt is null ? EAttempt.Fresh
                                   : EAttempt.Participant;
        }
        bool stopped = decision.Reason is "Persistence.VersionConflict" or "Persistence.Aborted";
        bool confirmed = stopped && decision.OperationId == id && decision.Outcome == EOutcome.Failed && receipt is not null
            && !string.IsNullOrEmpty(decision.Fingerprint) && (string.IsNullOrEmpty(receipt.Fingerprint) || string.Equals(receipt.Fingerprint, decision.Fingerprint, StringComparison.Ordinal));
        return confirmed ? EAttempt.Aborted
                         : EAttempt.Hold;
    }

    /// <summary>同期中の片側の候補を勝者にせず、無効な入力では有効版と選択条件まで確認します。</summary>
    /// <returns>他のワークフローの未確定書き込みは対象にしません。</returns>
    private async Task<bool> ReadyAsync(Probe probe, CancellationToken cancellationToken = default)
    {
        DurableEntry[] candidates = (await repository.GetConflictsAsync(probe.Scope, cancellationToken).ConfigureAwait(false))
            .Where(entry => string.Equals(entry.Scope, probe.Scope, StringComparison.Ordinal) && string.Equals(entry.Key, probe.Key, StringComparison.Ordinal)).ToArray();
        if (candidates.Length == 0 || !string.Equals(ContractJson.Hash(candidates.Select(entry => entry.Version).Order(StringComparer.Ordinal).ToArray()), probe.Versions, StringComparison.Ordinal)
            || await repository.HasPendingWriteAsync(probe.Scope, probe.Key, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        foreach (Guard guard in probe.Guards)
        {
            if (await repository.HasPendingWriteAsync(guard.Scope, guard.Key, cancellationToken).ConfigureAwait(false)
                || !string.Equals((await repository.ReadAsync(guard.Scope, guard.Key, cancellationToken).ConfigureAwait(false))?.Version, guard.Version, StringComparison.Ordinal))
            {
                return false;
            }
        }
        StateConflict conflict = ConflictInspection.Describe(candidates);
        if (probe.DisabledRevision is null)
        {
            return conflict.Resolvable && inactive.Find(conflict) is null;
        }
        return inactive.Find(conflict) is { } plan && string.Equals(plan.Revision, probe.DisabledRevision, StringComparison.Ordinal)
            && await inactive.CheckAsync(conflict, plan, cancellationToken).ConfigureAwait(false) is null;
    }

    /// <summary>生存通知の時刻ではなく、今回の合意に必要な実体を比較します。</summary>
    /// <returns>参加順によらない確認先の指紋です。</returns>
    private static string Members(PeerInfo[] members) => ContractJson.Hash(members.OrderBy(peer => peer.PeerId, StringComparer.Ordinal)
        .Select(peer => new { peer.PeerId, peer.HostId, peer.InstanceId }).ToArray());

    /// <summary>確認先と確認対象の指紋です。要求の ID は照会対象の自動操作 ID です。</summary>
    private sealed record Probe(string Coordinator, string Members, string Scope, string Key, string Versions, string? DisabledRevision, Guard[] Guards);

    /// <summary>設定の保存と同時に比較するスナップショットの編集保護です。</summary>
    private sealed record Guard(string Scope, string Key, string? Version);

    /// <summary>現在の参加者が証明できる保存段階です。</summary>
    private enum EAttempt
    {
        Hold,
        Fresh,
        Participant,
        Aborted,
        Unsupported,
    }
}
