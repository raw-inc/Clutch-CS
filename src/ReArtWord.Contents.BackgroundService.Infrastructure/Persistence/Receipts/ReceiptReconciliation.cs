using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

// LEGACY-FORMAT: prepared-commit-outcome-v1 — 準備後の同期で確定失敗を残した旧版の移行完了後に、Failed補正の互換処理を撤去します。
/// <summary>元操作と現在状態で証明できる保存成功だけを補完し、取消や別内容の結果を上書きしません。</summary>
internal static class ReceiptReconciliation
{
    /// <summary>元の局所結果を、通常の操作履歴保持で確認できる保存範囲です。</summary>
    internal static string AuditScope => "peer:receipt-reconciliation";

    /// <summary>どちらの Peer に競合が残っていても、結果以外が同じ操作なら現在版の交換を認めます。</summary>
    /// <returns>取り込んだ後に各保存先で証明を試みてよい組み合わせかどうかです。</returns>
    internal static bool IsCommitPair(DurableReceipt local, DurableReceipt remote)
        => PreparedCommit.IsConflict(local) && CanReconcile(local, remote)
            || PreparedCommit.IsConflict(remote) && CanReconcile(remote, local);

    /// <summary>既知の旧確定失敗または未確認結果と、同一内容の成功だけを候補にします。</summary>
    /// <returns>現在値による追加証明の対象かです。</returns>
    internal static bool CanReconcile(DurableReceipt? previous, DurableReceipt incoming)
    {
        if (previous is null || previous.OperationId != incoming.OperationId || incoming.Outcome != EOutcome.Succeeded || incoming.Entries.Count == 0
            || string.IsNullOrEmpty(incoming.Fingerprint) || !string.Equals(previous.Fingerprint, incoming.Fingerprint, StringComparison.Ordinal))
        {
            return false;
        }
        if (previous.Outcome != EOutcome.Unknown)
        {
            return previous.Outcome == EOutcome.Failed && previous.Entries.Count == 0 && string.Equals(previous.Reason, "Persistence.VersionConflict", StringComparison.Ordinal);
        }
        if (!string.Equals(previous.Reason, PreparedCommit.ConflictReason, StringComparison.Ordinal))
        {
            return !string.Equals(previous.Reason, RepositoryHistoryGuard.ExpiredReason, StringComparison.Ordinal);
        }

        // 確定時に競合した操作には元の変更が残るため、親版と削除も含めて全項目を照合できます。
        string version = previous.OperationId.ToString("N");
        return incoming.Reason is null && previous.OperationId != Guid.Empty && previous.Entries.Count == incoming.Entries.Count
            && previous.Entries.All(entry => DurableRepository.IsShared(entry.Scope) && string.Equals(entry.Version, version, StringComparison.Ordinal))
            && previous.Entries.DistinctBy(entry => (entry.Scope, entry.Key)).Count() == previous.Entries.Count
            && (ReferenceEquals(previous.Entries, incoming.Entries) || string.Equals(ContractJson.Hash(previous.Entries), ContractJson.Hash(incoming.Entries), StringComparison.Ordinal));
    }

    /// <summary>結果の再照会では、保存済みの本文自体にキーの欠落がないか元の要求指紋で確認します。</summary>
    /// <returns>準備した全項目を復元できたかどうかです。</returns>
    private static bool MatchesRequest(DurableReceipt receipt)
    {
        // 競合解消では単一の期待版を指定せず、確認した全候補を版順に渡します。
        // 保存時に先頭の候補が親版になるため、そのまま期待版に戻すと指紋が変わります。
        DurableMutation[] mutations = receipt.Entries.Select(entry =>
        {
            string? expected = entry.MergedVersions is null ? entry.ParentVersion
                                                            : null;
            return new DurableMutation(entry.Scope, entry.Key, expected, entry.Value, entry.MergedVersions);
        }).ToArray();

        return string.Equals(RepositoryCausality.Fingerprint(mutations), receipt.Fingerprint, StringComparison.Ordinal);
    }

    /// <summary>既に現在値またはその祖先へ到達した元操作だけを確認し、業務値は再適用しません。</summary>
    /// <returns>前結果を保全して元の保存結果を補完できたかです。</returns>
    internal static bool TryReconcile(RepositoryDocument document, DurableReceipt incoming)
    {
        DurableReceipt? previous = document.Receipts.GetValueOrDefault(incoming.OperationId);
        if (!CanReconcile(previous, incoming)
            || RepositoryHistoryGuard.FindExpired(document, incoming.OperationId) is not null)
        {
            return false;
        }
        document.Receipts[incoming.OperationId] = incoming;
        bool verified = incoming.Entries.All(entry => DurableRepository.IsShared(entry.Scope)
            && document.Entries.TryGetValue(DurableRepository.GetAddress(entry.Scope, entry.Key), out DurableEntry? current)
            && !document.Conflicts.Any(conflict => string.Equals(conflict.Scope, entry.Scope, StringComparison.Ordinal) && string.Equals(conflict.Key, entry.Key, StringComparison.Ordinal))
            && RepositoryMerge.IsAncestor(document, entry, current));
        if (!verified || PreparedCommit.IsConflict(previous) && !MatchesRequest(previous))
        {
            document.Receipts[incoming.OperationId] = previous!;
            return false;
        }
        string key = incoming.OperationId.ToString("N");
        NodeValue evidence = NodeValue.FromObject(new { Original = previous! with { Entries = [] }, OriginalHash = ContractJson.Hash(previous), ConfirmedHash = ContractJson.Hash(incoming), Time = DateTimeOffset.UtcNow });
        document.Entries[DurableRepository.GetAddress(AuditScope, key)] = new(AuditScope, key, key, evidence);
        return true;
    }
}
