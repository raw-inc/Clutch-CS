using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>現在版が進んだら、以前の復旧基準や未確定記録の保護を再評価します。</summary>
internal static class SqliteHistoryProtection
{
    /// <summary>現在値の変更や削除に合わせて、新旧の確認操作だけを再判定します。</summary>
    internal static void ReferenceChanged(SqliteConnection connection, SqliteTransaction transaction, DurableEntry? before, DurableEntry after)
    {
        using SqliteCommand command = new("""
            UPDATE history_candidates SET reviewed_hash=NULL
            WHERE (kind='receipt' AND key=$id) OR (kind='entry' AND key=$result)
            """, connection, transaction);
        foreach (Guid? operation in new[] { CurrentOperationHistory.Operation(before), CurrentOperationHistory.Operation(after) })
        {
            if (operation is not Guid id)
            {
                continue;
            }
            string key = id.ToString("N");
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", key);
            command.Parameters.AddWithValue("$result", DurableRepository.GetAddress("cluster:operations", key));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>変更と同じ取引で、依存する過去行だけを再確認対象へ戻します。</summary>
    internal static void Reconsider(SqliteConnection connection, SqliteTransaction transaction, string kind, string key, string? scope)
    {
        string entry = "entry", snapshots = "snapshots", workflows = "workflows", activation = "workflow.activation";
        string operational = "cluster.operational", effective = "cluster.operational.activation", operations = "cluster:operations";
        if (!string.Equals(kind, entry, StringComparison.Ordinal))
        {
            return;
        }
        using SqliteCommand command = new(string.Empty, connection, transaction);
        command.Parameters.AddWithValue("$key", key);
        string? historyScope = null;
        if (string.Equals(scope, workflows, StringComparison.Ordinal) || string.Equals(scope, activation, StringComparison.Ordinal))
        {
            historyScope = "workflow.history:" + JsonSerializer.Deserialize<string[]>(key)![1];
        }
        else if (string.Equals(scope, operational, StringComparison.Ordinal) || string.Equals(scope, effective, StringComparison.Ordinal))
        {
            historyScope = "cluster.operational.history";

            // 有効化だけが進む場合、新しいスナップショットがなくても旧有効版の保護を見直します。
            command.CommandText = """
                UPDATE history_candidates SET reviewed_hash=NULL WHERE eligible_after=9223372036854775807 AND kind='entry'
                AND key IN (SELECT key FROM records WHERE kind='entry' AND scope='snapshots'
                    AND json_extract(payload,'$.Value.Json.TargetId')=$target)
                """;
            command.Parameters.AddWithValue("$target", Configuration.Operational.ClusterConfigurationStore.Id);
            command.ExecuteNonQuery();
        }
        if (historyScope is not null)
        {
            command.CommandText = "UPDATE history_candidates SET reviewed_hash=NULL WHERE eligible_after=9223372036854775807 AND kind='entry' AND key IN (SELECT key FROM records WHERE kind='entry' AND scope=$history)";
            command.Parameters.AddWithValue("$history", historyScope);
            command.ExecuteNonQuery();
        }
        else if (string.Equals(scope, snapshots, StringComparison.Ordinal))
        {
            command.CommandText = """
                UPDATE history_candidates SET reviewed_hash=NULL WHERE eligible_after=9223372036854775807 AND kind='entry'
                AND key IN (SELECT key FROM records WHERE kind='entry' AND scope='snapshots'
                    AND json_extract(payload,'$.Value.Json.TargetId')=(SELECT json_extract(payload,'$.Value.Json.TargetId') FROM records WHERE kind='entry' AND key=$key))
                """;
            command.ExecuteNonQuery();
        }
        else if (string.Equals(scope, operations, StringComparison.Ordinal))
        {
            string operation = JsonSerializer.Deserialize<string[]>(key)![1];
            command.CommandText = """
                UPDATE history_candidates SET reviewed_hash=NULL WHERE (kind='entry' AND key=$member) OR (kind='receipt' AND key=$id)
                """;
            command.Parameters.AddWithValue("$id", operation);
            command.Parameters.AddWithValue("$member", DurableRepository.GetAddress("cluster:replication-members", operation));
            command.ExecuteNonQuery();
        }
    }
}
