using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Archives;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Archives;

/// <summary>中断時の保護範囲と、設定を一括保存した取引の版を元の参加先で照合します。</summary>
internal sealed class ArchiveProtection(IDurableRepository repository, PeerCluster cluster)
{
    /// <summary>編集保護を変更しない照会です。</summary>
    internal static string Inspection => "archive.protection";

    /// <summary>削除するワークフローも含め、取り込み前後のすべての編集先を保護します。</summary>
    /// <returns>この操作で取得する編集保護です。</returns>
    internal static SnapshotEditLock[] Desired(ArchiveImportPlan plan)
    {
        Guid id = plan.Preview.OperationId;
        return plan.Before.Workflows.Concat(plan.Incoming.Workflows).Select(item => item.Saved.Definition.Id).Distinct(StringComparer.Ordinal)
            .Select(workflow => new SnapshotEditLock(id, workflow, null)).Append(new(id, ClusterConfigurationStore.Id, null, true)).ToArray();
    }

    /// <summary>再起動後の照会先は同じ Peer と Host に限り、元の参加者を減らしません。</summary>
    /// <returns>書き込みは再送せず、現在の状態を読み取るための照会先です。</returns>
    internal PeerInfo? Current(PeerInfo original) => cluster.GetPeers().FirstOrDefault(peer => peer.Status == EPeerStatus.Ready
        && string.Equals(peer.PeerId, original.PeerId, StringComparison.Ordinal) && string.Equals(peer.HostId, original.HostId, StringComparison.Ordinal));

    /// <summary>設定が取り込み前と同じでも、共通設定の保護行は設定と同じ取引で更新されます。</summary>
    /// <returns>保護の所有者・範囲と、取得または反映に使った操作 ID の組み合わせです。</returns>
    internal async Task<ClusterResponse> InspectAsync(ClusterRequest request, CancellationToken cancellationToken = default)
    {
        Guid id = request.Payload.Json.GetGuid();
        List<SnapshotEditLock> owned = [];
        string? version = null;
        string configuration = "snapshot.configuration-locks";
        foreach (string scope in new[] { "snapshot.edit-locks", configuration })
        {
            if ((await repository.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false)).Count != 0)
            {
                return new(EOutcome.Unknown, Reason: "Archive.ProtectionConflict");
            }
            foreach (DurableEntry entry in await repository.ListAsync(scope, cancellationToken).ConfigureAwait(false))
            {
                SnapshotEditLock[] locks = entry.Value?.Json.Deserialize<SnapshotEditLock[]>(ContractJson.Options) ?? [];
                foreach (SnapshotEditLock item in locks.Where(item => item.OperationId == id))
                {
                    if (locks.Length != 1 || !string.Equals(item.WorkflowId, entry.Key, StringComparison.Ordinal)
                        || item.IsConfigurationParticipant != string.Equals(scope, configuration, StringComparison.Ordinal))
                    {
                        return new(EOutcome.Unknown, Reason: "Archive.ProtectionConflict");
                    }
                    owned.Add(item);
                    if (item.IsConfigurationParticipant && string.Equals(item.WorkflowId, ClusterConfigurationStore.Id, StringComparison.Ordinal))
                    {
                        version = entry.Version;
                    }
                }
            }
        }
        return new(EOutcome.Succeeded, NodeValue.FromObject(new Proof(Fingerprint(owned), version)));
    }

    /// <summary>履歴がない場合にも、設定の値や時刻だけでは反映済みと判定しません。</summary>
    /// <returns>取得時の全員が、同じ操作の同じ範囲と段階を確認できたかどうかです。</returns>
    internal async Task<bool> ConfirmAsync(ArchiveImportPlan plan, Guid phase, CancellationToken cancellationToken = default)
    {
        string expected = Fingerprint(Desired(plan)), version = phase.ToString("N");
        if (plan.Members.Count == 0 || cluster.IsDetached)
        {
            return false;
        }
        foreach (PeerInfo original in plan.Members)
        {
            PeerInfo? member = Current(original);
            if (member is null)
            {
                return false;
            }
            ClusterRequest request = new(Guid.NewGuid(), Inspection, member.PeerId, member.InstanceId, DateTimeOffset.UtcNow.AddSeconds(3), NodeValue.FromObject(plan.Preview.OperationId));
            ClusterResponse response = await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false);
            Proof? proof = response.Value?.Json.Deserialize<Proof>();
            if (response.Outcome != EOutcome.Succeeded || proof is null || !string.Equals(proof.Scope, expected, StringComparison.Ordinal)
                || !string.Equals(proof.Version, version, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>保護を外す前に確定済みの結果を残し、応答を失っても設定を取り込み直さずに済むようにします。</summary>
    /// <returns>この操作が保有する編集保護だけを解除した結果です。</returns>
    internal async Task<ConfigurationPhaseResult> ReleaseAsync(ArchiveImportPlan plan, IReadOnlyList<ArchiveStepResult> steps,
        Func<ArchiveOperationResult, CancellationToken, Task> save, CancellationToken cancellationToken = default){
        Guid id = plan.Preview.OperationId;
        await save(new(id, "releasing", false, EOutcome.Unknown, Steps: steps), cancellationToken).ConfigureAwait(false);
        if (cluster.IsDetached || plan.Members.Count == 0 || plan.Members.Any(member => Current(member) is null))
        {
            return new(EOutcome.Unknown, "Archive.ParticipantsChanged");
        }
        return await new SnapshotEditProtection(repository, cluster).ReleaseAsync(id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存先の列挙順を比較に含めません。</summary>
    /// <returns>所有者と対象範囲を表す指紋です。</returns>
    private static string Fingerprint(IEnumerable<SnapshotEditLock> locks)
        => ContractJson.Hash(locks.OrderBy(item => item.IsConfigurationParticipant).ThenBy(item => item.WorkflowId, StringComparer.Ordinal).ToArray());

    /// <summary>設定そのものを送らず、保護の範囲と保存版だけを照合します。</summary>
    private sealed record Proof(string Scope, string? Version);
}
