using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>全対象のファイル操作が予約を解放するまで、各段階の再照会に使う応答を保護します。</summary>
internal sealed class FileRequestHistory
{
    private readonly Func<string, HashSet<Guid>> select;
    private readonly Dictionary<string, HashSet<Guid>> needed = new(StringComparer.Ordinal);

    /// <summary>要求履歴が SQLite にある場合も、予約は実行用の保存先から読みます。</summary>
    internal FileRequestHistory(SqliteSession session, JsonFileRepository? runtime)
    {
        select = peer => runtime?.FileRequests(peer) ?? Select(session, peer);
    }

    /// <summary>要求履歴が JSON にある場合も、予約は実行用の保存先から読みます。</summary>
    internal FileRequestHistory(RepositoryDocument document, SqliteRepository? runtime)
    {
        select = peer =>
        {
            if (runtime is null)
            {
                return Select(document, peer);
            }
            using SqliteSession session = new(runtime.HistoryPath, write: false);
            return Select(session, peer);
        };
    }

    /// <summary>圧縮後も応答を照会できるため、本文を削除する直前にだけ、同じ保守処理で一度ずつ確認します。</summary>
    /// <returns>期限を過ぎても復旧に必要な要求かどうかです。</returns>
    internal bool Required(HistoryRow row)
    {
        if (HistoryRetentionPolicy.Category(row.Kind, row.Scope) != ERetentionCategory.RequestHistory)
        {
            return false;
        }
        string scope = row.Scope!;
        if (scope.StartsWith(BoundedRequestReceipts.Prefix, StringComparison.Ordinal))
        {
            scope = scope[BoundedRequestReceipts.Prefix.Length..];
        }
        string prefix = "receipts:";
        if (!scope.StartsWith(prefix, StringComparison.Ordinal) || JsonSerializer.Deserialize<string[]>(row.Key) is not [_, string key]
            || !Guid.TryParse(key, out Guid id))
        {
            return false;
        }
        string peer = scope[prefix.Length..];
        if (!needed.TryGetValue(peer, out HashSet<Guid>? requests))
        {
            requests = select(peer);
            needed.Add(peer, requests);
        }
        return requests.Contains(id);
    }

    /// <summary>JSON の現在値と競合候補を同じ文書から読みます。</summary>
    /// <returns>この Peer の処理で使う要求 ID です。</returns>
    internal static HashSet<Guid> Select(RepositoryDocument document, string peer)
        => Select(peer, scope => document.Entries.Values.Where(entry => string.Equals(entry.Scope, scope, StringComparison.Ordinal)),
            address => document.Entries.GetValueOrDefault(address), scope => document.Conflicts.Where(entry => string.Equals(entry.Scope, scope, StringComparison.Ordinal)));

    /// <summary>SQLite では予約台帳の範囲と操作 ID を指定し、過去の全操作を読み出しません。</summary>
    /// <returns>この Peer の処理で使う要求 ID です。</returns>
    private static HashSet<Guid> Select(SqliteSession session, string peer)
        => Select(peer, scope => session.List<DurableEntry>("entry", scope), address => session.Read<DurableEntry>("entry", address),
            scope => session.ReadConflicts(scope, CancellationToken.None));

    /// <summary>現役予約の ID から全対象操作を引き、共有中と明示離脱中の記録を混ぜずに照合します。</summary>
    /// <returns>同じ段階で候補が分かれている場合は、どちらを採用しても復旧できるよう両方の ID を残します。</returns>
    private static HashSet<Guid> Select(string peer, Func<string, IEnumerable<DurableEntry>> list, Func<string, DurableEntry?> read,
        Func<string, IEnumerable<DurableEntry>> conflicts){
        HashSet<Guid> requests = [];
        foreach (bool local in new[] { false, true })
        {
            string scope = FileReservationLedger.Scope(peer, local), slots = scope + ":slots";
            string transactions = local ? "peer:" + peer + ":file-transactions"
                                        : "file:transactions";
            HashSet<Guid> active = [];
            foreach (DurableEntry entry in list(scope).Concat(conflicts(scope)).Concat(list(slots)).Concat(conflicts(slots)))
            {
                if (entry.Value?.Json.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                JsonElement value = entry.Value.Json;
                if (string.Equals(entry.Scope, slots, StringComparison.Ordinal))
                {
                    active.Add(value.GetProperty("Id").GetGuid());
                    continue;
                }

                // 旧形式はスロットを使わず、予約 ID をキーにして全体を一件に保存します。
                foreach (JsonProperty field in value.EnumerateObject())
                {
                    if (Guid.TryParse(field.Name, out Guid id))
                    {
                        active.Add(id);
                    }
                }
            }
            string format = "N";
            foreach (Guid id in active)
            {
                if (read(DurableRepository.GetAddress(transactions, id.ToString(format))) is { } entry)
                {
                    AddTargets(entry, peer, requests);
                }
            }
            foreach (DurableEntry entry in conflicts(transactions))
            {
                if (Guid.TryParse(entry.Key, out Guid id) && active.Contains(id))
                {
                    AddTargets(entry, peer, requests);
                }
            }
        }
        return requests;
    }

    /// <summary>ノード本体は配送 ID、退避・補償・解放は開始時の方式で派生させた ID で照会します。</summary>
    private static void AddTargets(DurableEntry entry, string peer, HashSet<Guid> requests)
    {
        if (entry.Value is null || FileHistoryEligibility.Completed(entry))
        {
            return;
        }
        FileTransactionOperation operation = FileTransactionRecord.Read(entry.Value.Json);
        using DerivedIdentityScope identities = new(operation.IdentityFormat);
        foreach (RemoteExecutionRequest target in operation.Request.Targets.Where(target => string.Equals(target.TargetPeerId, peer, StringComparison.Ordinal)))
        {
            requests.Add(target.DeliveryId);
            requests.Add(FileStageClient.Identity(target.Id, "capture"));
            requests.Add(FileStageClient.Identity(target.Id, "restore"));
            requests.Add(FileStageClient.Identity(target.Id, "release"));
        }
    }
}
