using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;

/// <summary>元操作のローカル保存先と、保存前拒否結果を固定します。</summary>
/// <param name="Operation">他Peerへも渡せる論理範囲です。</param>
/// <param name="Backend">この保存領域内だけの物理媒体です。</param>
/// <param name="Result">跨媒体等で変更前に拒否した確定結果です。</param>
internal sealed record RoutingOwner(PersistenceOperationOwner Operation, EStorageBackend Backend, DurableReceipt? Result = null)
{
    /// <summary>結果の補正は元の要求を受理した媒体に限り、所有情報のない操作の保存先は推測しません。</summary>
    /// <returns>保存先、指紋、対象範囲がすべて元操作と一致するかどうかです。</returns>
    internal bool Owns(DurableReceipt receipt, EStorageBackend? backend)
        => Result is null && Backend == backend && Operation.OperationId == receipt.OperationId
            && !string.IsNullOrEmpty(Operation.Fingerprint) && string.Equals(Operation.Fingerprint, receipt.Fingerprint, StringComparison.Ordinal)
            && new HashSet<string>(Operation.Scopes, StringComparer.Ordinal).SetEquals(receipt.Entries.Select(entry => entry.Scope));
}
