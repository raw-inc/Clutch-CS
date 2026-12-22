using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;

/// <summary>送信側で期限を迎えた設定履歴が、複製先にはまだ残っている場合の照合です。</summary>
internal static class ConfigurationHistoryRenewal
{
    private static string WorkflowPrefix => "workflow.history:";

    /// <summary>過去と同じ設定へ戻すと、新たな保存でも履歴のキーは以前の内容ハッシュと一致します。</summary>
    /// <returns>複製元が履歴の新規追加を要求し、保存時刻を除く全項目が一致した場合だけ true です。</returns>
    internal static bool Matches(DurableMutation mutation, DurableEntry? current)
    {
        if (mutation.CausalVersion is null || mutation.ExpectedVersion is not null || mutation.ResolveVersions is not null
            || current?.Value is not { Kind: EValueKind.Json, DataType: null, Binary.IsEmpty: true } old
            || mutation.Value is not { Kind: EValueKind.Json, DataType: null, Binary.IsEmpty: true } next)
        {
            return false;
        }
        try
        {
            if (mutation.Scope.StartsWith(WorkflowPrefix, StringComparison.Ordinal))
            {
                StoredWorkflow? before = old.Json.Deserialize<StoredWorkflow>();
                StoredWorkflow? after = next.Json.Deserialize<StoredWorkflow>();
                return before is { Definition: not null, LocalOnly: false } && after is not null
                    && string.Equals(before.Definition.Id, mutation.Scope[WorkflowPrefix.Length..], StringComparison.Ordinal)
                    && string.Equals(before.Revision, mutation.Key, StringComparison.Ordinal)
                    && string.Equals(ContractJson.Hash(before.Definition), mutation.Key, StringComparison.Ordinal)
                    && Same(old, before) && Same(next, before with { SavedAt = after.SavedAt });
            }
            if (string.Equals(mutation.Scope, ClusterConfigurationStore.HistoryScope, StringComparison.Ordinal))
            {
                ClusterConfigurationStored? before = old.Json.Deserialize<ClusterConfigurationStored>();
                ClusterConfigurationStored? after = next.Json.Deserialize<ClusterConfigurationStored>();
                return before?.Snapshot is { Settings: not null, DerivedFromVersions: null, UnresolvedFields: null } snapshot && after?.Snapshot is not null
                    && string.Equals(snapshot.Revision, mutation.Key, StringComparison.Ordinal)
                    && string.Equals(ContractJson.Hash(snapshot.Settings), mutation.Key, StringComparison.Ordinal)
                    && Same(old, before) && Same(next, before with { Snapshot = snapshot with { SavedAt = after.Snapshot.SavedAt } });
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // 解釈できない履歴を上書きせず、通常の版不一致として扱います。
        }
        return false;
    }

    /// <summary>型への変換で未知の項目や反映方針の違いが隠れないよう、保存された JSON 全体と照合します。</summary>
    /// <returns>想定する記録の内容が過不足なく一致すれば true です。</returns>
    private static bool Same<T>(NodeValue actual, T expected)
        => string.Equals(ContractJson.Hash(actual.Json), ContractJson.Hash(NodeValue.FromObject(expected).Json), StringComparison.Ordinal);
}
