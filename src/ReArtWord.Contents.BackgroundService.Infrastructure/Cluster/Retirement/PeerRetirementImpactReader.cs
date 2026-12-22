using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.DeviceManagement.Power.Scheduling;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;

/// <summary>退役時に人の判断が必要な参照を抽出します。設定本文、ログ、ファイル名は応答に含めません。</summary>
internal sealed class PeerRetirementImpactReader(PeerCluster cluster, IDurableRepository repository)
{
    private static readonly HashSet<string> workflowScopes = new(["workflows", "workflow.activation"], StringComparer.Ordinal);
    private static readonly HashSet<string> configurationScopes = new(["cluster.operational", "cluster.operational.activation", "updates", HostPowerScheduleStore.Scope], StringComparer.Ordinal);

    /// <summary>保存版と反映版の両方を調べ、無効な定義や、以前の参加者を必要とする確認も残します。</summary>
    /// <returns>この Peer で観測した参照と未確定の操作 ID です。</returns>
    internal async Task<PeerRetirementImpact[]> ReadAsync(PeerRetirementTarget target, CancellationToken cancellationToken = default)
    {
        List<PeerRetirementImpact> items = [];
        HashSet<string> groups = cluster.GetHostGroups().Where(item => item.Value.Contains(target.HostId, StringComparer.Ordinal))
            .Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        foreach (string group in groups)
        {
            items.Add(new(cluster.LocalPeerId, "Group", group));
        }
        IReadOnlyList<DurableEntry> entries = (await repository.ReadCurrentStateAsync(cancellationToken).ConfigureAwait(false)).Entries;
        foreach (DurableEntry entry in entries)
        {
            if (entry.Value is null)
            {
                continue;
            }
            if (workflowScopes.Contains(entry.Scope))
            {
                Workflow(items, entry, target, groups);
                continue;
            }
            string? purpose = Purpose(entry, target);
            if (purpose is not null)
            {
                items.Add(new(cluster.LocalPeerId, purpose, entry.Scope + "/" + entry.Key, entry.Version));
            }
        }
        await PendingAsync(items, target, cancellationToken).ConfigureAwait(false);
        return items.Distinct().OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal)
            .ThenBy(item => item.Version, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Host と Peer を区別し、直接指定とグループ経由の両方を表示します。</summary>
    private void Workflow(List<PeerRetirementImpact> items, DurableEntry entry, PeerRetirementTarget target, HashSet<string> groups)
    {
        StoredWorkflow? saved = entry.Value!.Json.Deserialize<StoredWorkflow>();
        if (saved?.Definition?.Nodes is null)
        {
            throw new InvalidDataException("ワークフローの参照先を確認できません。");
        }
        foreach (NodeDefinition node in saved.Definition.Nodes)
        {
            if (node.Target?.Peers?.Contains(target.PeerId, StringComparer.Ordinal) == true || node.Target?.Groups?.Any(groups.Contains) == true
                || References(node.Settings, target, groups) || node.Inputs?.Values.Any(input => References(input.Json, target, groups)) == true)
            {
                string kind = "DisabledWorkflow";
                if (saved.Definition.Enabled)
                {
                    kind = "Workflow";
                }
                items.Add(new(cluster.LocalPeerId, kind, entry.Scope + "/" + entry.Key + "/" + node.Id, entry.Version));
            }
        }
    }

    /// <summary>対象 Host の予定と、固定メンバーに当該 Peer が含まれる確認を分けます。</summary>
    /// <returns>対象への参照がなければ null です。</returns>
    private static string? Purpose(DurableEntry entry, PeerRetirementTarget target)
    {
        if (string.Equals(entry.Key, target.HostId, StringComparison.Ordinal))
        {
            if (string.Equals(entry.Scope, HostPowerScheduleStore.WakeProfiles, StringComparison.Ordinal))
            {
                return "WakeOnLan";
            }
            if (string.Equals(entry.Scope, HostPowerScheduleStore.Scope, StringComparison.Ordinal))
            {
                return "PowerSchedule";
            }
        }
        if ((CurrentOperationHistory.IsScope(entry.Scope) || configurationScopes.Contains(entry.Scope))
            && References(entry.Value!.Json, target))
        {
            if (entry.Scope.StartsWith(SourcePcAssignments.ScopePrefix, StringComparison.Ordinal))
            {
                return "Assignment";
            }
            if (CurrentOperationHistory.IsScope(entry.Scope))
            {
                return "Schedule";
            }
            return "Configuration";
        }
        return null;
    }

    /// <summary>準備と確定の記録は照会のみとし、元の確認対象から退役予定の Peer を除きません。</summary>
    /// <returns>対象に結び付く結果不明と、対象をまだ特定できない受信側の予約です。</returns>
    private async Task PendingAsync(List<PeerRetirementImpact> items, PeerRetirementTarget target, CancellationToken cancellationToken = default)
    {
        foreach (DurableEntry entry in await repository.ListAsync("cluster:operations", cancellationToken).ConfigureAwait(false))
        {
            if (entry.Value?.Json.ValueKind == JsonValueKind.Object && entry.Value.Json.TryGetProperty(nameof(DurableReceipt.Outcome), out JsonElement outcome)
                && outcome.Deserialize<EOutcome>() == EOutcome.Unknown)
            {
                DurableEntry? members = await repository.ReadAsync("cluster:replication-members", entry.Key, cancellationToken).ConfigureAwait(false);
                if (members?.Value is null || References(members.Value.Json, target))
                {
                    items.Add(new(cluster.LocalPeerId, "Unknown", entry.Key, entry.Version));
                }
            }
        }
        if (repository is IPreparedOperations pending)
        {
            // SQLite と JSON の共有予約索引はいずれも一度に 64 件まで読み取れます。
            int pageSize = 64;
            Guid cursor = Guid.Empty;
            do
            {
                IReadOnlyList<Guid> page = await pending.ReadPreparedIdsAsync(cursor, pageSize, cancellationToken).ConfigureAwait(false);
                foreach (Guid id in page)
                {
                    string key = id.ToString("N");
                    DurableEntry? members = await repository.ReadAsync("cluster:replication-members", key, cancellationToken).ConfigureAwait(false);
                    if (members?.Value is null || References(members.Value.Json, target))
                    {
                        items.Add(new(cluster.LocalPeerId, "Prepared", key));
                    }
                }
                if (page.Count < pageSize)
                {
                    return;
                }
                cursor = page[^1];
            }
            while (cursor != Guid.Empty);
        }
    }

    /// <summary>式や説明に含まれる部分文字列を対象と取り違えないよう、値全体を比較します。</summary>
    /// <returns>識別子に一致する値かどうかです。</returns>
    private static bool References(JsonElement value, PeerRetirementTarget target, HashSet<string>? groups = null) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Any(child => References(child, target, groups)),
        JsonValueKind.Object => value.EnumerateObject().Any(property => References(property.Value, target, groups)),
        JsonValueKind.String => value.ValueEquals(target.PeerId) || value.ValueEquals(target.HostId) || groups?.Contains(value.GetString()!) == true,
        _ => false,
    };
}
