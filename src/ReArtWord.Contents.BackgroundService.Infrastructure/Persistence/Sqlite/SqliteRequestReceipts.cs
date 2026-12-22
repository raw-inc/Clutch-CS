using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

/// <summary>要求の完了記録は一件ずつ照合し、新規行を追加する SQL は同じ取引内で再利用します。</summary>
internal static class SqliteRequestReceipts
{
    /// <summary>同じキーが複数回届く場合も、直前の書込みを反映した状態で次の要求を判定します。</summary>
    /// <returns>耐久保存後の個別結果です。比較条件を満たさない項目だけが null です。</returns>
    internal static IReadOnlyList<DurableEntry?> CompareExchange(string path, IReadOnlyList<ReceiptWrite> writes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (ReceiptWrite write in writes)
        {
            RequestReceiptPersistence.Validate(write.Scope, write.Key, write.Value);
        }
        using SqliteSession session = new(path);
        using SqliteCommand insert = session.HistoryCommand();
        insert.CommandText = "INSERT INTO records(kind,key,scope,payload,hash) VALUES('entry',$key,$scope,$payload,$hash)";
        SqliteParameter key = insert.Parameters.Add("$key", SqliteType.Text);
        SqliteParameter scope = insert.Parameters.Add("$scope", SqliteType.Text);
        SqliteParameter payload = insert.Parameters.Add("$payload", SqliteType.Text);
        SqliteParameter hash = insert.Parameters.Add("$hash", SqliteType.Text);
        DurableEntry?[] results = new DurableEntry?[writes.Count];
        for (int index = 0; index < writes.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReceiptWrite write = writes[index];
            string address = DurableRepository.GetAddress(write.Scope, write.Key);
            DurableEntry? previous = session.Read<DurableEntry>("entry", address);
            if (!string.Equals(previous?.Version, write.ExpectedVersion, StringComparison.Ordinal) || session.HasPendingWrite(write.Scope, write.Key)
                || previous is null && SqliteHistoryGuard.IsRetiredKey(session, write.Scope, write.Key))
            {
                continue;
            }
            DurableEntry entry = new(write.Scope, write.Key, Guid.NewGuid().ToString("N"), write.Value.Copy(), write.ExpectedVersion);
            if (previous is null)
            {
                // 即時取引内で通常行にも圧縮履歴にもないことを確認済みです。
                // 大量の新規受付で毎回 UPDATE を試さず、履歴の分類予約は通常の保存と同じ取引に残します。
                string json = JsonSerializer.Serialize(entry);
                key.Value = address;
                scope.Value = write.Scope;
                payload.Value = json;
                hash.Value = SqlitePayload.Hash(json);
                if (insert.ExecuteNonQuery() != 1)
                {
                    throw new InvalidDataException("要求の受付記録を追加できませんでした。");
                }
                SqliteHistoryCandidates.Enqueue(insert.Connection!, insert.Transaction!, "entry", address, write.Scope, DateTimeOffset.UtcNow);
            }
            else
            {
                // 既存の版を更新する場合は、圧縮済みの索引も通常の保存処理で切り替えます。
                RepositoryDocument document = new();
                document.Entries[address] = entry;
                session.Save(document);
            }
            results[index] = entry;
        }
        cancellationToken.ThrowIfCancellationRequested();
        session.Commit();
        return results;
    }
}
