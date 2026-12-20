using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

/// <summary>同じSQLite取引の復旧基準だけを再利用し、取引内の書換えで失効させます。</summary>
internal sealed class SqliteHistoryHeads(SqliteConnection connection, SqliteTransaction transaction, Func<string, DurableEntry?> readCurrent)
{
    private long revision = -1;
    private readonly HashSet<string> snapshotKeys = new(StringComparer.Ordinal);
    private bool snapshotsLoaded;
    private readonly Dictionary<string, DurableEntry?> currentEntries = new(StringComparer.Ordinal);

    /// <summary>読取り中の固定状態を再利用し、保存・削除後は同じ取引内でも再取得します。</summary>
    /// <returns>現在の最新取得を指す保存キーかです。</returns>
    internal bool ContainsSnapshot(string address)
    {
        Refresh();
        if (!snapshotsLoaded)
        {
            snapshotKeys.UnionWith(ReadSnapshots());
            foreach (string id in OperationalSnapshotEvidence.Select(readCurrent, OperationalSnapshots()))
            {
                snapshotKeys.Add(DurableRepository.GetAddress("snapshots", id));
            }
            snapshotsLoaded = true;
        }
        return snapshotKeys.Contains(address);
    }

    /// <summary>保存版と反映版の本文を、履歴件数分読み直さず同じ固定状態から照合します。</summary>
    /// <returns>現在の定義が参照している履歴版かです。</returns>
    internal bool ContainsRevision(string scope, string key, string expected)
    {
        Refresh();
        string address = DurableRepository.GetAddress(scope, key);
        if (!currentEntries.TryGetValue(address, out DurableEntry? current))
        {
            current = readCurrent(address);
            currentEntries.Add(address, current);
        }
        string property = "Revision";
        return current?.Value is { } value && RetainedHistoryEligibility.HasProperty(value.Json, property, expected);
    }

    /// <summary>同じ取引の更新・削除も反映し、別の取引へ本文を持ち越しません。</summary>
    private void Refresh()
    {
        using SqliteCommand changes = new("SELECT total_changes()", connection, transaction);
        long current = (long)changes.ExecuteScalar()!;
        if (current != revision)
        {
            snapshotKeys.Clear();
            snapshotsLoaded = false;
            currentEntries.Clear();
            revision = current;
        }
    }

    /// <summary>共通設定だけを新しい順に照合し、巨大な実行時スナップショットの本文は読み込みません。</summary>
    /// <returns>同じ取引で確認した共通設定の取得記録です。</returns>
    private IEnumerable<SnapshotRecord> OperationalSnapshots()
    {
        using SqliteCommand command = new("""
            SELECT key FROM records WHERE kind='entry' AND scope='snapshots'
                AND json_extract(payload,'$.Value.Json.TargetId')=$target
            ORDER BY json_extract(payload,'$.Value.Json.CapturedAt') DESC,key DESC
            """, connection, transaction);
        command.Parameters.AddWithValue("$target", ClusterConfigurationStore.Id);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (readCurrent(reader.GetString(0))?.Value?.Json.Deserialize<SnapshotRecord>() is { } snapshot)
            {
                yield return snapshot;
            }
        }
    }

    /// <summary>本文への索引でBLOBの逐次書込みを妨げず、対象ごとの同時刻の並び順も維持します。</summary>
    /// <returns>一度の走査で取得した各領域・対象・種類の最新キーです。</returns>
    private HashSet<string> ReadSnapshots()
    {
        using SqliteCommand command = new("""
            SELECT key FROM (
                SELECT key,ROW_NUMBER() OVER (
                    PARTITION BY scope,json_extract(payload,'$.Value.Json.TargetId'),json_extract(payload,'$.Value.Json.Kind')
                    ORDER BY json_extract(payload,'$.Value.Json.CapturedAt') DESC,key DESC) AS position
                FROM records WHERE kind='entry' AND (scope='snapshots' OR scope GLOB '*:detached-snapshots')
            ) WHERE position=1
            """, connection, transaction);
        using SqliteDataReader reader = command.ExecuteReader();
        HashSet<string> result = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }
}
