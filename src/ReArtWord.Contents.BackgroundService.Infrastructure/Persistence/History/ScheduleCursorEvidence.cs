using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>予約時の操作結果から、現在の予定位置を照合するための情報だけを残します。</summary>
internal static class ScheduleCursorEvidence
{
    /// <summary>照合記録の保存先です。ローカルの記録を一括で共有せず、同期する受付位置と一致するものだけを渡します。</summary>
    internal static string Scope => "cluster:schedule-cursor-evidence";

    /// <summary>入力本文が通常の同期対象から外れる前に、現在位置と一致する成功結果を記録します。</summary>
    internal static void Preserve(DurableReceipt receipt, Func<string, DurableEntry?> read, RepositoryDocument metadata)
    {
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            return;
        }
        foreach (DurableEntry entry in receipt.Entries)
        {
            if (!CurrentOperationHistory.IsCursor(entry.Scope) || CurrentOperationHistory.Operation(entry) != receipt.OperationId)
            {
                continue;
            }
            string address = DurableRepository.GetAddress(entry.Scope, entry.Key);
            string fingerprint = ContractJson.Hash(entry.Value);
            if (read(address) is not { Value: not null } current || !string.Equals(fingerprint, ContractJson.Hash(current.Value), StringComparison.Ordinal)
                || !AllowsConfirmation(read, receipt.OperationId))
            {
                continue;
            }

            // 一回ごとに追加せず、同じ予定位置の証拠は上書きします。元の操作結果は期限切れのままです。
            Save(metadata, address, receipt.OperationId, fingerprint);
        }
    }

    /// <summary>操作元に複製結果が残っている場合は、その PC だけの書き込み成功で全体の結果不明を覆さないようにします。</summary>
    /// <returns>複製結果を持たない参加先か、操作元で成功が確認されている場合に限ります。</returns>
    private static bool AllowsConfirmation(Func<string, DurableEntry?> read, Guid operation)
    {
        DurableEntry? journal = read(DurableRepository.GetAddress("cluster:operations", operation.ToString("N")));
        return journal is null || journal.Value is { } value && HistoryJson.TryGet(value.Json, nameof(DurableReceipt.Outcome), out JsonElement outcome)
            && outcome.ValueKind == JsonValueKind.Number && outcome.TryGetInt32(out int number) && number == (int)EOutcome.Succeeded;
    }

    /// <summary>現在の共有版に一致する照合記録だけを書き出します。競合候補と離脱中の局所版は対象外です。</summary>
    /// <returns>予約の本文を含まない確認情報です。</returns>
    internal static ScheduleCursorProof[]? Export(IReadOnlyList<DurableEntry> entries, Func<string, DurableEntry?> read,
        IReadOnlyCollection<RetiredOperation>? retired, Func<Guid, DurableReceipt?> readReceipt, bool staged = false){
        List<ScheduleCursorProof>? proofs = null;
        HashSet<Guid>? archived = null;
        foreach (IGrouping<(string Scope, string Key), DurableEntry> group in entries.Where(entry => CurrentOperationHistory.IsCursor(entry.Scope)
            && DurableRepository.IsShared(entry.Scope)).GroupBy(entry => (entry.Scope, entry.Key)))
        {
            if (group.Count() != 1 || group.First() is not { Value: not null } entry || CurrentOperationHistory.Operation(entry) is not Guid operation)
            {
                continue;
            }
            string address = DurableRepository.GetAddress(entry.Scope, entry.Key);
            DurableEntry? evidence = read(DurableRepository.GetAddress(Scope, address));
            string hash = ContractJson.Hash(entry.Value);
            bool sameOperation = string.Equals(evidence?.Version, operation.ToString("N"), StringComparison.Ordinal);
            bool confirmed = sameOperation
                && evidence?.Value?.Json is { ValueKind: JsonValueKind.String } value && string.Equals(value.GetString(), hash, StringComparison.Ordinal);

            // 段階同期では、圧縮前でも元の操作結果が背景取得に回ります。入力本文を転送せず、送信側で現在位置だけを照合します。
            // 通常の同期で元の結果を読み直すのは、旧版で照合記録を作らずに圧縮した場合だけです。
            if (!sameOperation && (staged || retired is not null))
            {
                if (!staged)
                {
                    archived ??= retired!.Where(item => item.Shared && item.Outcome == EOutcome.Succeeded).Select(item => item.Id).ToHashSet();
                }
                if ((staged || archived!.Contains(operation)) && readReceipt(operation) is { Outcome: EOutcome.Succeeded } receipt
                    && receipt.OperationId == operation && AllowsConfirmation(read, operation))
                {
                    confirmed = receipt.Entries.Any(item => string.Equals(item.Scope, entry.Scope, StringComparison.Ordinal)
                        && string.Equals(item.Key, entry.Key, StringComparison.Ordinal) && string.Equals(ContractJson.Hash(item.Value), hash, StringComparison.Ordinal));
                }
            }
            if (confirmed)
            {
                (proofs ??= []).Add(new(entry.Scope, entry.Key, entry.Version, operation, hash));
            }
        }
        return proofs?.ToArray();
    }

    /// <summary>差分の受信時も、同時に届いた位置が実際に採用された場合だけ確認情報を保存します。</summary>
    internal static void Import(RepositoryDocument document, RepositorySnapshot snapshot)
    {
        if (snapshot.ScheduleProofs is null or { Count: 0 })
        {
            return;
        }
        HashSet<(string Scope, string Key, string Version)> incoming = snapshot.Entries
            .Where(item => CurrentOperationHistory.IsCursor(item.Scope)).Select(item => (item.Scope, item.Key, item.Version)).ToHashSet();
        foreach (ScheduleCursorProof proof in snapshot.ScheduleProofs)
        {
            if (proof is null || string.IsNullOrEmpty(proof.Scope) || string.IsNullOrEmpty(proof.Key) || proof.OperationId == Guid.Empty
                || !DurableRepository.IsShared(proof.Scope) || !CurrentOperationHistory.IsCursor(proof.Scope)
                || !incoming.Contains((proof.Scope, proof.Key, proof.Version)))
            {
                continue;
            }
            string address = DurableRepository.GetAddress(proof.Scope, proof.Key);
            if (document.Entries.GetValueOrDefault(address) is { Value: not null } entry
                && string.Equals(entry.Version, proof.Version, StringComparison.Ordinal) && CurrentOperationHistory.Operation(entry) == proof.OperationId
                && string.Equals(ContractJson.Hash(entry.Value), proof.ValueHash, StringComparison.Ordinal)
                && !document.Conflicts.Any(other => string.Equals(other.Scope, proof.Scope, StringComparison.Ordinal)
                    && string.Equals(other.Key, proof.Key, StringComparison.Ordinal)))
            {
                Save(document, address, proof.OperationId, proof.ValueHash);
            }
        }
    }

    /// <summary>元の操作結果を復元せず、受付位置ごとに一件だけ記録します。</summary>
    private static void Save(RepositoryDocument document, string address, Guid operation, string hash)
        => document.Entries[DurableRepository.GetAddress(Scope, address)] = new(Scope, address, operation.ToString("N"), NodeValue.FromObject(hash));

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
