using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Values;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Targets;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

/// <summary>待受のPC選択を共有し、通常の負荷変動では担当を維持します。</summary>
public sealed class SourcePcAssignments
{
    /// <summary>ワークフローごとに分離する担当保存領域の接頭辞です。</summary>
    public static string ScopePrefix => "execution:source-pcs:";
    private readonly PeerCluster cluster;
    private readonly IDurableRepository repository;
    private readonly ReplicatedEntryConfirmation confirmation;
    private readonly SourceSupervisor sources;
    private readonly NodeRegistry registry;
    private readonly Func<IReadOnlyDictionary<string, ResourceSample>> observations;
    private readonly TimeProvider clock;
    private readonly Dictionary<(string Workflow, string Node), FailedAttempt> attempts = [];

    private static readonly AssignmentSnapshot empty = new([]);
    private AssignmentSnapshot snapshot = empty;

    /// <summary>診断には未確定の理由も渡します。実行先の解決には確認済みの担当だけを使います。</summary>
    public IReadOnlyCollection<SourceAssignmentCheck> Checks => Volatile.Read(ref snapshot).Entries.Values;

    /// <summary>通常の共有保存と、反映済みワークフローの参照元を接続します。</summary>
    public SourcePcAssignments(PeerCluster cluster, IDurableRepository repository, SourceSupervisor sources, NodeRegistry registry,
        Func<IReadOnlyDictionary<string, ResourceSample>> observations, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(observations);
        this.cluster = cluster;
        this.repository = repository;
        confirmation = new(cluster, repository);
        this.sources = sources;
        this.registry = registry;
        this.observations = observations;
        clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>現在の設定に対応する確認済み担当だけを返します。</summary>
    /// <returns>担当PC。設定変更後の未確定担当はnull。</returns>
    public TargetResolution? Read(string workflowId, string nodeId)
    {
        CompiledWorkflow? plan = sources.GetEffective(workflowId);
        SourcePcAssignment? assignment = Volatile.Read(ref snapshot).Entries.GetValueOrDefault((workflowId, nodeId)).Assignment;
        if (assignment is null || plan?.FindNode(nodeId) is not { } node || !string.Equals(assignment.ChoiceRevision, ChoiceRevision(plan, node), StringComparison.Ordinal))
        {
            return null;
        }
        EExecutionScope scope = node.PcExecution == EPcExecutionMode.All ? EExecutionScope.All
                                                                         : EExecutionScope.One;
        return new(scope, assignment.Targets, Selection: assignment.Decision);
    }

    /// <summary>設定・参加実体の変化に必要な担当だけを更新し、確認後に公開します。</summary>
    /// <returns>反映済みの継続入力についての担当確認。</returns>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        CompiledWorkflow[] plans = sources.GetEffectiveWorkflows().Where(plan => plan.Definition.Enabled && 0 < plan.PcSelections?.Count).ToArray();
        if (plans.Length == 0)
        {
            attempts.Clear();
            Volatile.Write(ref snapshot, empty);
            return;
        }
        HashSet<(string Workflow, string Node)> active = plans.SelectMany(plan => plan.PcSelections!.Keys.Select(node => (plan.Definition.Id, node))).ToHashSet();
        foreach ((string Workflow, string Node) removed in attempts.Keys.Where(key => !active.Contains(key)).ToArray())
        {
            attempts.Remove(removed);
        }
        PeerInfo[] observedPeers = cluster.GetPeers().ToArray();
        PeerInfo[] members = observedPeers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).ToArray();
        bool detached = observedPeers.Any(peer => peer.InstanceId == cluster.LocalInstanceId && peer.Status == EPeerStatus.Detached);
        bool owner = detached || string.Equals(cluster.CoordinatorId, cluster.LocalPeerId, StringComparison.Ordinal);
        string? sharedVersion = null;
        if (repository is ISharedChangeStamp changed)
        {
            sharedVersion = await changed.ReadSharedChangeStampAsync(cancellationToken).ConfigureAwait(false);
        }
        string membershipContext = ContractJson.Hash(new { owner, detached, Peers = observedPeers.OrderBy(peer => peer.PeerId, StringComparer.Ordinal)
            .Select(peer => new { peer.PeerId, peer.HostId, peer.InstanceId, peer.Status, peer.Priority, peer.Address }).ToArray() });

        Dictionary<(string Workflow, string Node), SourceAssignmentCheck> next = [];
        IReadOnlyDictionary<string, ResourceSample> samples = observations();
        foreach (CompiledWorkflow plan in plans)
        {
            string scope = ScopePrefix + plan.Definition.Id;
            if (detached)
            {
                scope = "peer:" + cluster.LocalPeerId + ":" + scope;
            }
            foreach (KeyValuePair<string, IReadOnlyList<PcSelection>> choice in plan.PcSelections!)
            {
                if (plan.FindNode(choice.Key) is not { } node || registry.Find(node.Type) is not ISourceNode)
                {
                    continue;
                }
                try
                {
                    (SourcePcAssignment? assignment, string? reason) = await ResolveAsync(plan, node, scope, members, samples, owner, detached, sharedVersion, membershipContext, cancellationToken).ConfigureAwait(false);
                    if (assignment is not null)
                    {
                        attempts.Remove((plan.Definition.Id, node.Id));

                        // 再起動前の自分を指す記録は、別の PC が引き継いだ証拠にはなりません。
                        if (assignment.Targets.Any(peer => peer.InstanceId != cluster.LocalInstanceId && string.Equals(peer.PeerId, cluster.LocalPeerId, StringComparison.Ordinal)))
                        {
                            reason = "source.assignmentStale";
                        }
                    }
                    if (assignment is not null || reason is not null)
                    {
                        next[(plan.Definition.Id, node.Id)] = new(plan, node, assignment, reason);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or System.Data.Common.DbException or JsonException or InvalidOperationException or ArgumentException)
                {
                    // 保存先や設定値を含む例外本文は管理画面へ渡しません。
                    next[(plan.Definition.Id, node.Id)] = new(plan, node, null, "source.assignmentCheckFailed");
                }
            }
        }
        Volatile.Write(ref snapshot, new(next));
    }

    /// <summary>既存担当を照合し、必要な場合だけCoordinatorが新しい担当を保存します。</summary>
    /// <returns>確認済みの担当または未確定の理由です。新規登録直後の共有待ちに限り、どちらも null です。</returns>
    private async Task<(SourcePcAssignment? Assignment, string? ReasonCode)> ResolveAsync(CompiledWorkflow plan, Contracts.Workflow.NodeDefinition node, string scope, PeerInfo[] members,
        IReadOnlyDictionary<string, ResourceSample> samples, bool owner, bool detached, string? sharedVersion, string membershipContext, CancellationToken cancellationToken = default){
        string revision = ChoiceRevision(plan, node);
        string readContext = ContractJson.Hash(new { revision, scope, membershipContext, node.PcExecution });
        (string Workflow, string Node) attemptKey = (plan.Definition.Id, node.Id);
        FailedAttempt? previous = attempts.GetValueOrDefault(attemptKey);
        IReadOnlyList<PcSelection> choices = plan.PcSelections![node.Id];
        if (sharedVersion is not null && previous is not null && clock.GetElapsedTime(previous.Started) < TimeSpan.FromSeconds(previous.DelaySeconds) && !choices.Any(UsesResource)
            && string.Equals(previous.ReadVersion, sharedVersion, StringComparison.Ordinal) && string.Equals(previous.ReadContext, readContext, StringComparison.Ordinal))
        {
            // 保存だけでなく、待機中の同じ担当本文・競合集合・確定履歴の読取りも開始しません。
            return (null, previous.ReasonCode);
        }
        long coordinatorRevision = cluster.CoordinatorRevision;
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(scope, node.Id, cancellationToken).ConfigureAwait(false);
        DurableEntry[] candidates = conflicts.Where(candidate => string.Equals(candidate.Key, node.Id, StringComparison.Ordinal)).ToArray();
        if (candidates.Length != 0 && (!owner || candidates.Any(candidate => candidate.Value?.Json.Deserialize<SourcePcAssignment>(ContractJson.Options) is not { } assignment
            || !string.Equals(assignment.WorkflowId, plan.Definition.Id, StringComparison.Ordinal) || !string.Equals(assignment.NodeId, node.Id, StringComparison.Ordinal))))
        {
            return Defer(attemptKey, "conflict:" + revision, sharedVersion, readContext, "source.assignmentConflict");
        }
        SourcePcAssignment? saved = entry?.Value?.Json.Deserialize<SourcePcAssignment>(ContractJson.Options);
        bool same = candidates.Length == 0 && saved is not null && string.Equals(saved.ChoiceRevision, revision, StringComparison.Ordinal) && Valid(saved, plan.Definition.Id, node.Id);
        bool expired = false;
        if (same)
        {
            ReplicatedEntryConfirmation.EConfirmation status = await confirmation.InspectAsync(entry!, saved!.OperationId, saved.ConfirmedPeers, detached, cancellationToken).ConfigureAwait(false);
            expired = status == ReplicatedEntryConfirmation.EConfirmation.Expired;
            if (status is ReplicatedEntryConfirmation.EConfirmation.Unconfirmed or ReplicatedEntryConfirmation.EConfirmation.HistoryPending
                || expired && (!owner || string.IsNullOrEmpty(entry!.Version) || await repository.HasPendingWriteAsync(scope, node.Id, cancellationToken).ConfigureAwait(false)))
            {
                return Defer(attemptKey, "confirm:" + saved.OperationId.ToString("N"), sharedVersion, readContext,
                    expired ? "source.assignmentExpired"
                            : "source.assignmentUnconfirmed");
            }
        }

        // 旧版で操作履歴だけが消えた担当は、負荷選択を含めて現在の設定から決め直します。
        // 同じ PC が選ばれても旧操作は再送せず、読み取った担当の版を条件に新しい操作で確定します。
        bool usable = same && !expired && saved!.Targets.All(target => PeerStatusRules.CanParticipate(target.Status)
            || (detached && target.InstanceId == cluster.LocalInstanceId));
        if (!owner)
        {
            if (!usable)
            {
                // 受信ポートの変更時も、設定が新しい担当の記録より先に届くことがあります。
                // 初回の配信待ちだけは通常の再照会を待ち、担当を確認できなければ通知します。
                bool initial = previous is null && cluster.CoordinatorId is not null && IsFirstSelection(attemptKey, revision, entry, saved);
                string? reason = initial ? null
                                         : "source.assignmentPending";
                return Defer(attemptKey, "waiting:" + revision, sharedVersion, readContext, reason);
            }
            return (saved, null);
        }
        PeerInfo[] peers = cluster.GetPeers().ToArray();
        if (expired)
        {
            // 履歴の照会中にも Peer は参加・離脱します。再選択と複製先の固定には同じ時点の一覧を使います。
            members = peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).ToArray();
        }
        if (usable && choices.Any(UsesResource) && saved!.Targets.All(target => peers.Any(peer => peer.InstanceId == target.InstanceId
            && (PeerStatusRules.CanParticipate(peer.Status) || (detached && peer.InstanceId == cluster.LocalInstanceId)))))
        {
            return (saved, null);
        }
        TargetResolution resolved = new PcSelectionResolver(peers, samples, clock.GetUtcNow(), cluster.LocalInstanceId).Resolve(choices, node.PcExecution);
        PeerInfo[] available = resolved.Peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)
            || (detached && peer.InstanceId == cluster.LocalInstanceId)).ToArray();
        if (resolved.Error is not null || available.Length == 0)
        {
            // 停止・再参加中の観測は担当変更として保存せず、利用可能な実体を確認してから共有します。
            return Defer(attemptKey, "unavailable:" + revision, sharedVersion, readContext,
                candidates.Length != 0 ? "source.assignmentConflict"
                                       : "source.pcUnavailable");
        }
        if (usable && saved!.Targets.Select(peer => (peer.PeerId, peer.InstanceId)).ToHashSet().SetEquals(available.Select(peer => (peer.PeerId, peer.InstanceId))))
        {
            return (saved, null);
        }
        IReadOnlyList<string>? resolveVersions = null;
        if (candidates.Length != 0)
        {
            // 担当は現在設定から導く内部記録です。古い実体のどちらかを選ばず、固定した全候補に対して再選択を保存します。
            resolveVersions = candidates.Select(item => item.Version).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        string attemptIdentity = ContractJson.Hash(new { revision, Version = entry?.Version, resolveVersions,
            Targets = available.Select(peer => new { peer.PeerId, peer.InstanceId }).ToArray(), Members = members.OrderBy(peer => peer.PeerId, StringComparer.Ordinal).Select(peer => new { peer.PeerId, peer.InstanceId }).ToArray() });

        if (previous is not null && string.Equals(previous.Identity, attemptIdentity, StringComparison.Ordinal) && clock.GetElapsedTime(previous.Started) < TimeSpan.FromSeconds(previous.DelaySeconds))
        {
            attempts[attemptKey] = previous with { ReadVersion = sharedVersion, ReadContext = readContext };
            return (null, previous.ReasonCode);
        }
        if (expired && !CanReassign(plan, members, saved!, detached, coordinatorRevision))
        {
            return (null, "source.assignmentExpired");
        }
        SourcePcAssignment candidate = new(Guid.NewGuid(), plan.Definition.Id, node.Id, revision, available, resolved.Selection!, members);
        DurableMutation mutation = new(scope, node.Id, entry?.Version, NodeValue.FromObject(candidate), resolveVersions);
        DurableReceipt receipt;
        if (detached)
        {
            receipt = await repository.ApplyBatchAsync(candidate.OperationId, [mutation], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            receipt = await cluster.ReplicateFixedAsync(candidate.OperationId, [mutation], members, cancellationToken).ConfigureAwait(false);
        }
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            return Defer(attemptKey, attemptIdentity, sharedVersion, readContext,
                candidates.Length != 0 ? "source.assignmentConflict"
                                       : "source.assignmentSaveFailed");
        }
        if (expired && !CanReassign(plan, members, saved!, detached, coordinatorRevision))
        {
            return (null, "source.assignmentExpired");
        }
        return (candidate, null);
    }

    /// <summary>同じ設定のまま担当の記録を失った場合は、新しい設定の配信待ちと区別してすぐに通知します。</summary>
    /// <returns>初めて参照する未登録のノードか、設定だけが変わり、前回確認した担当が残っている場合に限り true です。</returns>
    private bool IsFirstSelection((string Workflow, string Node) key, string revision, DurableEntry? entry, SourcePcAssignment? saved)
    {
        if (!Volatile.Read(ref snapshot).Entries.TryGetValue(key, out SourceAssignmentCheck previous))
        {
            return entry is null;
        }
        return previous.ReasonCode is null && previous.Assignment is { } confirmed && saved?.OperationId == confirmed.OperationId
            && !string.Equals(confirmed.ChoiceRevision, revision, StringComparison.Ordinal);
    }

    /// <summary>担当の照会・複製中に設定や決定権、参加実体が変わった場合は次の巡回で選び直します。</summary>
    /// <returns>同じ参加者に対して引き続き担当を決定できるかどうかです。</returns>
    private bool CanReassign(CompiledWorkflow plan, PeerInfo[] members, SourcePcAssignment saved, bool detached, long coordinatorRevision)
    {
        if (!ReferenceEquals(sources.GetEffective(plan.Definition.Id), plan))
        {
            return false;
        }
        if (detached)
        {
            return cluster.IsDetached && cluster.CoordinatorRevision == coordinatorRevision;
        }
        return saved.ConfirmedPeers is not null && 0 < saved.ConfirmedPeers.Count && cluster.CanReconfirm(coordinatorRevision, members, saved.ConfirmedPeers);
    }

    /// <summary>同じ条件への再確認間隔は経過時間で測ります。設定・共有状態・参加実体の変化では待たずに読取りから再確認します。</summary>
    /// <returns>再確認までの巡回でも同じ理由を表示します。</returns>
    private (SourcePcAssignment? Assignment, string? ReasonCode) Defer((string Workflow, string Node) key, string identity, string? readVersion, string readContext, string? reasonCode)
    {
        FailedAttempt? previous = attempts.GetValueOrDefault(key);
        int delay = 1;
        if (previous is not null && string.Equals(previous.Identity, identity, StringComparison.Ordinal))
        {
            delay = Math.Min(5, previous.DelaySeconds * 2);
        }
        attempts[key] = new(identity, delay, clock.GetTimestamp(), readVersion, readContext, reasonCode);
        return (null, reasonCode);
    }

    /// <summary>表示位置と安全停止方針の編集では待受の担当を作り直しません。</summary>
    /// <returns>待受設定と選択条件の内容識別子。</returns>
    private static string ChoiceRevision(CompiledWorkflow plan, Contracts.Workflow.NodeDefinition node)
        => plan.PcSelectionRevisions?.GetValueOrDefault(node.Id) ?? string.Empty;

    /// <summary>入れ子の比較対象も含め、観測値で担当を選んだ条件か確認します。</summary>
    /// <returns>リソース条件が含まれる場合はtrue。</returns>
    private static bool UsesResource(PcSelection selection) => selection.Lowest is not null || selection.Within?.Any(UsesResource) == true;

    /// <summary>保存対象と実体のない担当を通常の選択として扱いません。</summary>
    /// <returns>対象に対応する担当記録か。</returns>
    public static bool Valid(SourcePcAssignment assignment, string workflowId, string nodeId)
        => assignment is not null && assignment.OperationId != Guid.Empty && string.Equals(assignment.WorkflowId, workflowId, StringComparison.Ordinal)
            && string.Equals(assignment.NodeId, nodeId, StringComparison.Ordinal) && assignment.ChoiceRevision.Length == 64
            && IntegerRange.Contains(assignment.Targets.Count, 1, 128)
            && assignment.Targets.All(peer => peer.InstanceId != Guid.Empty && !string.IsNullOrWhiteSpace(peer.PeerId) && !string.IsNullOrWhiteSpace(peer.HostId))
            && assignment.Targets.Select(peer => peer.HostId).Distinct(StringComparer.Ordinal).Count() == assignment.Targets.Count;

    /// <summary>担当とその診断を一度に公開し、巡回途中の状態を実行先の判定に使わせません。</summary>
    private sealed record AssignmentSnapshot(Dictionary<(string Workflow, string Node), SourceAssignmentCheck> Entries);

    /// <summary>同じ確認条件で失敗を量産せず、設定・参加実体の変化では直ちに再確認する期限です。</summary>
    private sealed record FailedAttempt(string Identity, int DelaySeconds, long Started, string? ReadVersion, string ReadContext, string? ReasonCode);
}
