using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Conflicts;

/// <summary>無効な入力には担当を選ばず、同じ選択条件から分岐した担当の記録だけを閉じます。</summary>
internal sealed class InactiveSourceConflict(IDurableRepository repository, PeerCluster cluster, WorkflowStore workflows, NodeRegistry registry)
{
    private static string Activation => "workflow.activation";
    private static string Definitions => "workflows";

    /// <summary>自動解消の保留理由は管理画面用のコピーだけに付けます。</summary>
    /// <returns>ほかの競合や自動入力の開始判定に影響しない一覧です。</returns>
    internal async Task<IReadOnlyList<StateConflict>> DescribeAsync(IReadOnlyList<StateConflict> conflicts, CancellationToken cancellationToken = default)
    {
        StateConflict[] result = ContractJson.Copy(conflicts).ToArray();
        for (int index = 0; index < result.Length; index++)
        {
            StateConflict item = result[index];
            if (Find(item) is { } plan)
            {
                string? reason = await CheckAsync(item, plan, cancellationToken).ConfigureAwait(false);
                result[index] = item with { AssignmentHold = reason ?? "source.inactiveReconciliation" };
            }
        }
        return result;
    }

    /// <summary>草稿の ON/OFF ではなく、反映済みの設定を基準に判断します。</summary>
    /// <returns>無効化されたワークフローに属する担当なら、その反映版です。</returns>
    internal CompiledWorkflow? Find(StateConflict conflict)
    {
        if (conflict.Scope.StartsWith(SourcePcAssignments.ScopePrefix, StringComparison.Ordinal)
            && workflows.GetEffective?.Invoke(conflict.Scope[SourcePcAssignments.ScopePrefix.Length..]) is { Definition.Enabled: false } plan)
        {
            return plan;
        }
        return null;
    }

    /// <summary>無効な入力の競合が残ったとき、担当を自動で破棄できない理由を返します。</summary>
    /// <returns>自動解消を保留した理由。解消の条件が揃っていれば null です。</returns>
    internal async Task<string?> CheckAsync(StateConflict conflict, CompiledWorkflow plan, CancellationToken cancellationToken = default)
    {
        string id = plan.Definition.Id;
        if (!conflict.Resolvable || plan.FindNode(conflict.Key) is not { } node || registry.Find(node.Type) is not ISourceNode
            || plan.PcSelectionRevisions?.GetValueOrDefault(node.Id) is not { } revision || !Matches(conflict, id, revision))
        {
            return "source.inactiveSelection";
        }
        if (await repository.HasPendingWriteAsync(conflict.Scope, node.Id, cancellationToken).ConfigureAwait(false)
            || await repository.HasPendingWriteAsync(Activation, id, cancellationToken).ConfigureAwait(false)
            || await repository.HasPendingWriteAsync(Definitions, id, cancellationToken).ConfigureAwait(false))
        {
            return "source.inactivePending";
        }
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(Activation, id, cancellationToken).ConfigureAwait(false);
        if (conflicts.Any(item => string.Equals(item.Key, id, StringComparison.Ordinal)) || !Disabled(entry, plan)
            || (await repository.ReadWithConflictsAsync(Definitions, id, cancellationToken).ConfigureAwait(false)).Conflicts.Any(item => string.Equals(item.Key, id, StringComparison.Ordinal)))
        {
            return "source.inactiveWorkflow";
        }
        return null;
    }

    /// <summary>元の操作は再送せず、全候補版を親とする削除を現在の参加者に保存します。</summary>
    /// <returns>担当の合意がない間や保存が競合したときは、次の巡回で改めて候補を検査します。</returns>
    internal async Task RetireAsync(IReadOnlyList<DurableEntry> candidates, CompiledWorkflow plan, CancellationToken cancellationToken = default)
    {
        StateConflict conflict = ConflictInspection.Describe(candidates);
        if (await CheckAsync(conflict, plan, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }
        string id = plan.Definition.Id;
        SourceAssignmentMembership view = new(cluster);
        string[] versions = conflict.Candidates.Select(item => item.Version).Order(StringComparer.Ordinal).ToArray();
        string hash = ContractJson.Hash(new { Kind = "source.retire", conflict.Id, versions, plan.Revision });
        Guid operation = await DerivedRootIdentity.CreateAsync(repository, candidates, hash, cancellationToken).ConfigureAwait(false);
        if (!view.Detached && view.CanAssign([]) && ReferenceEquals(workflows.GetEffective?.Invoke(id), plan))
        {
            await cluster.ReplicateFixedAsync(operation, [new(conflict.Scope, conflict.Key, null, null, versions)], view.Members, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>削除の根拠となる反映版が、照合中も同じ内容で保存されているか確認します。</summary>
    /// <returns>無効な定義と保存版の両方が一致した場合だけ true です。</returns>
    private static bool Disabled(DurableEntry? entry, CompiledWorkflow plan)
    {
        try
        {
            return entry?.Value?.Json.Deserialize<StoredWorkflow>() is { Definition.Enabled: false, LocalOnly: false } stored
                && string.Equals(stored.Revision, plan.Revision, StringComparison.Ordinal)
                && string.Equals(ContractJson.Hash(stored.Definition), stored.Revision, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>担当の選択結果だけが異なることを確認し、ユーザーが編集した選択条件の違いは残します。</summary>
    /// <returns>すべての候補が同じ入力・選択条件を指している場合に true です。</returns>
    private static bool Matches(StateConflict conflict, string id, string revision)
        => 2 <= conflict.Candidates.Count && conflict.Candidates.All(candidate =>
            candidate.Value?.Json.Deserialize<SourcePcAssignment>(ContractJson.Options) is { } assignment
            && SourcePcAssignments.Valid(assignment, id, conflict.Key) && string.Equals(assignment.ChoiceRevision, revision, StringComparison.Ordinal)
            && assignment.Decision is not null && assignment.ConfirmedPeers is not null
            && SourceAssignmentMembership.ContainsTargets(assignment.ConfirmedPeers, assignment.Targets));
}
