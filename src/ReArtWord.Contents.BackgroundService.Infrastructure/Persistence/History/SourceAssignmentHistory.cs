using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>PC 選択の待受が現在の担当を確認するために必要な操作結果だけを保護します。</summary>
internal static class SourceAssignmentHistory
{
    private static readonly string detachedScope = ":" + SourcePcAssignments.ScopePrefix;

    /// <summary>共有担当のほか、離脱中は自分の Peer 内に保存した担当を照合します。</summary>
    /// <returns>待受の担当を保存する用途かどうかです。</returns>
    internal static bool IsScope(string scope)
        => scope.StartsWith(SourcePcAssignments.ScopePrefix, StringComparison.Ordinal)
            || scope.StartsWith("peer:", StringComparison.Ordinal) && scope.Contains(detachedScope, StringComparison.Ordinal);

    /// <summary>競合解消で保存版だけ変わることがあるため、本文が参照する操作 ID を使います。</summary>
    /// <returns>担当の確定に使った操作 ID です。</returns>
    internal static Guid? Operation(DurableEntry? entry)
    {
        if (entry?.Value is { } value && HistoryJson.TryGet(value.Json, nameof(SourcePcAssignment.OperationId), out JsonElement id)
            && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out Guid operation) && operation != Guid.Empty)
        {
            return operation;
        }
        return null;
    }

    /// <summary>操作元の複製結果と各 Peer の保存結果に、現在の担当と同じ内容があるかを確認します。</summary>
    /// <returns>担当が交代した後の旧操作や、同じ本文を別の操作で書き戻した結果は保護しません。</returns>
    internal static bool Required(DurableReceipt? receipt, Func<string, DurableEntry?> read)
    {
        if (receipt?.Outcome != EOutcome.Succeeded)
        {
            return false;
        }
        foreach (DurableEntry entry in receipt.Entries)
        {
            if (IsScope(entry.Scope) && Operation(entry) == receipt.OperationId
                && read(DurableRepository.GetAddress(entry.Scope, entry.Key)) is { Value: not null } current
                && string.Equals(ContractJson.Hash(current.Value), ContractJson.Hash(entry.Value), StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
