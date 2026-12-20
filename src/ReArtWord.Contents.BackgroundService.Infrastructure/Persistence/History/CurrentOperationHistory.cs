using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>待ち受けの担当や予定入力の現在値を確認するために必要な操作結果を保護します。</summary>
internal static class CurrentOperationHistory
{
    private static readonly string detachedSource = ":" + SourcePcAssignments.ScopePrefix;
    private static readonly string detachedCursor = ":" + ScheduleCursorStore.ScopePrefix;
    private static readonly string detachedIndex = ":" + ScheduledInputStore.IndexScope;
    private static readonly string detachedInput = ":" + ScheduledInputStore.InputScope;

    /// <summary>共有中と明示離脱中のどちらでも、同じ種類の記録を保護します。</summary>
    /// <returns>現在値が確認操作を参照する保存領域かどうかです。</returns>
    internal static bool IsScope(string scope)
        => Matches(scope, SourcePcAssignments.ScopePrefix, detachedSource) || IsCursor(scope) || IsIndex(scope) || IsInput(scope);

    /// <summary>予定位置はワークフローごとに保存します。</summary>
    /// <returns>時間指定の進行位置を記録する領域かどうかです。</returns>
    internal static bool IsCursor(string scope) => Matches(scope, ScheduleCursorStore.ScopePrefix, detachedCursor);

    /// <summary>予定入力を保存する領域です。</summary>
    /// <returns>個別の入力記録かどうかです。</returns>
    private static bool IsInput(string scope) => Matches(scope, ScheduledInputStore.InputScope, detachedInput);

    /// <summary>未完了の回を列挙する索引の領域です。</summary>
    /// <returns>予定入力の索引かどうかです。</returns>
    private static bool IsIndex(string scope) => Matches(scope, ScheduledInputStore.IndexScope, detachedIndex);

    /// <summary>離脱時の Peer 固有の接頭辞も含めて判定します。</summary>
    /// <returns>ワークフロー単位の領域は接頭辞、共通領域は名前全体の一致です。</returns>
    private static bool Matches(string scope, string name, string detachedName)
    {
        string peer = "peer:", separator = ":";
        if (scope.StartsWith(name, StringComparison.Ordinal))
        {
            return name.EndsWith(separator, StringComparison.Ordinal) || scope.Length == name.Length;
        }
        if (!scope.StartsWith(peer, StringComparison.Ordinal))
        {
            return false;
        }
        if (name.EndsWith(separator, StringComparison.Ordinal))
        {
            return scope.Contains(detachedName, StringComparison.Ordinal);
        }
        return scope.EndsWith(detachedName, StringComparison.Ordinal);
    }

    /// <summary>競合解消で保存版だけ変わることがあるため、本文が参照する操作 ID を使います。</summary>
    /// <returns>現在の値を保存した操作 ID です。</returns>
    internal static Guid? Operation(DurableEntry? entry)
    {
        if (entry?.Value is not { } value)
        {
            return null;
        }
        string property = IsInput(entry.Scope) || IsIndex(entry.Scope) ? nameof(ScheduledInputIndex.ChangeId)
                                                                       : nameof(SourcePcAssignment.OperationId);
        if (HistoryJson.TryGet(value.Json, property, out JsonElement id)
            && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out Guid operation) && operation != Guid.Empty)
        {
            return operation;
        }
        return null;
    }

    /// <summary>終了済みの予定入力を除き、参加直後の待ち受けで照合する操作だけを抽出します。</summary>
    /// <returns>現在の担当、受付位置、索引、未完了入力が参照する操作 ID です。</returns>
    internal static HashSet<Guid> References(IReadOnlyList<DurableEntry> entries)
    {
        HashSet<Guid> result = [];
        foreach (DurableEntry entry in entries)
        {
            if (IsScope(entry.Scope) && (!IsInput(entry.Scope) || Pending(entry)) && Operation(entry) is Guid id)
            {
                result.Add(id);
            }
        }
        return result;
    }

    /// <summary>操作元の複製結果と各 Peer の保存結果を、現在値が参照している間だけ保護します。</summary>
    /// <returns>同じ本文を別の操作で書き戻した場合も、参照先の操作だけが対象です。</returns>
    internal static bool Required(DurableReceipt? receipt, Func<string, DurableEntry?> read)
    {
        if (receipt?.Outcome != EOutcome.Succeeded)
        {
            return false;
        }
        foreach (DurableEntry entry in receipt.Entries)
        {
            // 入力と同時に進めた予定位置だけを理由に、終了済みの入力本文まで残しません。
            // 未完了分は入力自身が保護し、本文を削除するときは位置の照合に必要な情報だけを残します。
            if (!IsScope(entry.Scope) || IsCursor(entry.Scope) && 1 < receipt.Entries.Count
                || IsInput(entry.Scope) && !Pending(entry))
            {
                continue;
            }
            if (Operation(entry) == receipt.OperationId
                && read(DurableRepository.GetAddress(entry.Scope, entry.Key)) is { Value: not null } current
                && Operation(current) == receipt.OperationId
                && string.Equals(ContractJson.Hash(current.Value), ContractJson.Hash(entry.Value), StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>配送許可済みでも、結果が未確定なら引き継ぎ時の再配送防止に記録が必要です。</summary>
    /// <returns>入力の保持を終えていないかどうかです。</returns>
    private static bool Pending(DurableEntry entry)
        => entry.Value is { } value && (!HistoryJson.TryGet(value.Json, nameof(ScheduledInputRecord.Outcome), out JsonElement outcome)
            || outcome.ValueKind == JsonValueKind.Null);
}
