using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;

/// <summary>複製元が全員の結果を記録するまで、各保存先の照合に必要な一件だけを保護します。</summary>
internal static class ReplicationHold
{
    /// <summary>同期で届いた他の Peer の保存結果と区別するため、保護は準備した媒体にだけ記録します。</summary>
    internal static string Scope => "cluster:replication-holds";

    /// <summary>保存準備と同時に、複製元からの確認を待つ操作を登録します。</summary>
    internal static void Reserve(RepositoryDocument document, Guid operation, string fingerprint)
    {
        string key = operation.ToString("N");
        document.Entries[DurableRepository.GetAddress(Scope, key)] = new(Scope, key, key, NodeValue.FromObject(fingerprint));
    }

    /// <summary>準備を消費した後は、現在値が別の操作で上書きされても、元操作の結果が必要です。</summary>
    /// <returns>この保存先が複製元からの確認を待っているかどうかです。</returns>
    internal static bool Required(RepositoryDocument document, Guid operation)
    {
        string key = operation.ToString("N");
        if (document.Entries.ContainsKey(DurableRepository.GetAddress(Scope, key)))
        {
            return true;
        }

        // 更新前に開始した操作には確認待ちの印がありません。複製元に判断が残っていれば、その結果も保護します。
        DurableEntry? journal = document.Entries.GetValueOrDefault(DurableRepository.GetAddress("cluster:operations", key));
        return journal?.Value is { } value && HistoryJson.TryGet(value.Json, nameof(DurableReceipt.Outcome), out JsonElement outcome)
            && HistoryJson.Unknown(outcome);
    }

    /// <summary>対象の保護と未確定の台帳だけを検索し、過去の確定結果を展開しません。</summary>
    /// <returns>現行の参加先、または旧形式を含む複製元で保護が必要かどうかです。</returns>
    internal static bool Required(SqliteSession session, Guid operation)
    {
        string key = operation.ToString("N");
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = """
            SELECT 1 FROM records WHERE kind='entry' AND key=$hold
            UNION ALL
            SELECT 1 FROM replication_recovery WHERE operation=$id LIMIT 1
            """;
        command.Parameters.AddWithValue("$hold", DurableRepository.GetAddress(Scope, key));
        command.Parameters.AddWithValue("$id", key);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>保護解除は元の保存先、全員への通知完了は複製台帳と同じ媒体に記録します。</summary>
    /// <returns>同じ通知が届いても、別の操作に対する保護は解除しません。</returns>
    internal static Task<bool> ReleaseAsync(IDurableRepository repository, IReadOnlyList<ReplicationRelease> releases, bool origin, CancellationToken cancellationToken = default)
    {
        if (repository is RoutedRepository routed)
        {
            return routed.HistoryAccessAsync(() => ReleaseAll(routed, releases, origin, cancellationToken), cancellationToken);
        }
        return Task.FromResult(ReleaseAll(repository, releases, origin, cancellationToken));
    }

    /// <summary>用途別に媒体が分かれる場合も、どの媒体の解除に失敗しても再通知できるようにします。</summary>
    /// <returns>元の準備を保護した媒体を先に処理し、最後に再通知の記録を外します。</returns>
    private static bool ReleaseAll(IDurableRepository repository, IReadOnlyList<ReplicationRelease> releases, bool origin, CancellationToken cancellationToken)
    {
        if (repository is RoutedRepository routed)
        {
            IDurableRepository?[] stores = [routed.HistoryStore, routed.JsonHistoryStore];
            return stores.OfType<IDurableRepository>().All(store => Release(store, releases, false, cancellationToken))
                && (!origin || stores.OfType<IDurableRepository>().All(store => Release(store, releases, true, cancellationToken)));
        }
        return Release(repository, releases, false, cancellationToken) && (!origin || Release(repository, releases, true, cancellationToken));
    }

    /// <summary>同じ操作 ID と要求の指紋を検査し、解除と保守索引の更新を一つの取引にまとめます。</summary>
    /// <returns>解除済みの通知を受け直しても成功します。</returns>
    private static bool Release(IDurableRepository store, IReadOnlyList<ReplicationRelease> releases, bool settlement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (store is JsonFileRepository json)
        {
            return json.ReleaseConfirmations(releases, settlement, cancellationToken);
        }
        if (store is not SqliteRepository sqlite)
        {
            return false;
        }
        using SqliteSession session = new(sqlite.HistoryPath, write: true);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = """
            DELETE FROM records WHERE kind='entry' AND key=$hold;
            UPDATE history_candidates SET reviewed_hash=NULL WHERE kind='receipt' AND key=$id;
            """;
        foreach (ReplicationRelease item in releases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string kind = "entry";
            if (session.Read<DurableEntry>(kind, item.Address(settlement)) is not { } hold)
            {
                continue;
            }
            string prepared = "prepared", key = item.Id.ToString("N");
            if (!item.Matches(hold, settlement) || session.Read<PreparedBatch>(prepared, key) is not null)
            {
                return false;
            }
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$hold", item.Address(settlement));
            command.Parameters.AddWithValue("$id", item.Id.ToString("N"));
            command.ExecuteNonQuery();
        }
        session.Commit();
        return true;
    }
}
