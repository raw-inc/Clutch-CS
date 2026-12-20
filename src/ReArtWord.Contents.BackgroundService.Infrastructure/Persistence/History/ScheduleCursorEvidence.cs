using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>予約時の操作結果から、現在の予定位置を照合するための情報だけを残します。</summary>
internal static class ScheduleCursorEvidence
{
    /// <summary>この保存先で照合した結果です。別の Peer の確認には流用しません。</summary>
    internal static string Scope => "cluster:schedule-cursor-evidence";

    /// <summary>同じ取引で保存した入力本文を削除する前に、現在位置と一致する成功結果を記録します。</summary>
    internal static void Preserve(DurableReceipt receipt, Func<string, DurableEntry?> read, RepositoryDocument metadata)
    {
        foreach (DurableEntry entry in receipt.Entries)
        {
            if (!CurrentOperationHistory.IsCursor(entry.Scope) || CurrentOperationHistory.Operation(entry) != receipt.OperationId)
            {
                continue;
            }
            string address = DurableRepository.GetAddress(entry.Scope, entry.Key);
            string fingerprint = ContractJson.Hash(entry.Value);
            if (read(address) is not { Value: not null } current || !string.Equals(fingerprint, ContractJson.Hash(current.Value), StringComparison.Ordinal))
            {
                continue;
            }

            // 一回ごとに追加せず、同じ予定位置の証拠は上書きします。元の操作結果は期限切れのままです。
            metadata.Entries[DurableRepository.GetAddress(Scope, address)] = new(Scope, address, receipt.OperationId.ToString("N"), NodeValue.FromObject(fingerprint));
        }
    }

    /// <summary>現在のカーソルが参照する操作と値が両方一致した場合に限り、削除済みの入力本文なしで位置を確認します。</summary>
    /// <returns>値が一致すれば true、不一致なら false、元の操作の証拠がなければ null です。</returns>
    internal static async ValueTask<bool?> MatchesAsync(IDurableRepository repository, DurableEntry entry, Guid operation, CancellationToken cancellationToken = default)
    {
        DurableEntry? proof = await repository.ReadAsync(Scope, DurableRepository.GetAddress(entry.Scope, entry.Key), cancellationToken).ConfigureAwait(false);
        string expected = operation.ToString("N");
        if (proof is null || !string.Equals(proof.Version, expected, StringComparison.Ordinal))
        {
            return null;
        }
        return proof.Value?.Json is { ValueKind: JsonValueKind.String } hash && string.Equals(hash.GetString(), ContractJson.Hash(entry.Value), StringComparison.Ordinal);
    }
}
