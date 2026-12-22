using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence.History;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>件数または時間の先着で、履歴本文を含まない復旧基準点を取得します。</summary>
internal static class SqliteHistoryCheckpoints
{
    /// <summary>初回基準点を一つ作り、以後は変更がある時だけ条件を評価します。</summary>
    /// <returns>今回新しい基準点を保存したかです。</returns>
    internal static bool Capture(string path, DataRetentionSettings policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        Prepared? prepared;
        using (SqliteSession reader = new(path, write: false))
        {
            prepared = Prepare(reader, policy, now, cancellationToken);
        }
        return prepared is not null && Publish(path, prepared, cancellationToken);
    }

    /// <summary>共有状態、競合、保持境界、確定件数を同じ読取り取引から取得します。</summary>
    /// <returns>この時点を復元できる基準点です。変更がなく取得不要なら null です。</returns>
    internal static Prepared? Prepare(SqliteSession session, DataRetentionSettings policy, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Plan(session, policy, now, cancellationToken)?.Invoke();

    /// <summary>読取り取引を維持したまま、本文を展開せずに基準点の作成要否を判定します。</summary>
    /// <returns>呼出元が取引を閉じる前に一度だけ実行する処理です。保守が不要なら null です。</returns>
    internal static Func<Prepared?>? Plan(SqliteSession session, DataRetentionSettings policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? request = RequestVersion(session);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name='history_events'),0)";
        long sequence = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT sequence,created_at FROM history_checkpoints ORDER BY sequence DESC,created_at DESC,rowid DESC LIMIT 1";
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                long previous = reader.GetInt64(0);
                DateTimeOffset created = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
                if (request is null && (sequence <= previous || sequence - previous < policy.CheckpointEvents && now < created.AddDays(policy.CheckpointDays)))
                {
                    return null;
                }
            }
        }
        if (sequence == 0 && request is null)
        {
            // 取込みだけで初期化された保存先では、確定件数が 0 でも既に共有値がある場合があります。
            command.CommandText = "SELECT 1 FROM records WHERE kind IN ('entry','conflict') AND " + SqliteSharedFingerprint.ScopeFilter + " LIMIT 1";
            if (command.ExecuteScalar() is null)
            {
                return null;
            }
        }
        return () => Build(session, policy, now, sequence, request, cancellationToken);
    }

    /// <summary>判定と同じ読取り時点から、単独で復旧できる基準点の本文を生成します。</summary>
    /// <returns>保存対象の現在値がなければ null です。</returns>
    private static Prepared? Build(SqliteSession session, DataRetentionSettings policy, DateTimeOffset now, long sequence, string? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DurableEntry[] current = session.List<DurableEntry>("entry", sharedOnly: true, cancellationToken: cancellationToken).Concat(session.List<DurableEntry>("conflict", sharedOnly: true, cancellationToken: cancellationToken))
            .Where(entry => HistoryRetentionPolicy.Category("entry", entry.Scope) is null).Distinct().ToArray();
        if (current.Length == 0)
        {
            return null;
        }
        RepositoryDocument metadata = new();
        SqliteCausality.Load(session, metadata, current.Select(entry => (entry.Scope, entry.Key)));
        SqliteHistoryGuard.Load(session, metadata);
        RepositorySnapshot snapshot = new(current, [], CausalEntries: RepositoryCausality.Export(metadata, current), LegacyEntries: RepositoryLegacyAncestry.Export(metadata, current),
            HistoryBoundary: RepositoryHistoryGuard.Read(metadata), RetiredOperations: SqliteHistoryGuard.Export(session),
            RetiredKeys: SqliteHistoryGuard.ExportKeys(session), RetiredRanges: SqliteRetiredRanges.Export(session));
        Guid epoch = SqliteSharedChanges.Read(session).Epoch;
        string? head = LastStored(session);

        // 以降は取得済みの値だけを使います。エンコード中まで読取り取引を残すと、
        // WAL を使わない保存先では他の書込みが確定できません。
        session.Commit();
        cancellationToken.ThrowIfCancellationRequested();
        byte[] raw = HistoryCheckpointCodec.Encode(snapshot);
        int? days = policy.Window(ERetentionCategory.Snapshots).TotalDays;
        return new(epoch, head, request, sequence, now, days, raw, HistoryCheckpointCodec.Hash(raw));
    }

    /// <summary>後続の取込みや他の保守が先に確定した場合は、その要求と基準点を優先します。</summary>
    /// <returns>基準点と、その取得要求の解除を一緒に確定できたかどうかです。</returns>
    internal static bool Publish(string path, Prepared prepared, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqliteSession session = new(path);

        // 通常の共有更新は取得時点より後のイベントです。現在の件数にすり替えたり、
        // 更新のたびに作成をやり直したりせず、次の基準点に引き継ぎます。
        if (SqliteSharedChanges.Read(session).Epoch != prepared.Epoch || !string.Equals(LastStored(session), prepared.Head, StringComparison.Ordinal)
            || !string.Equals(RequestVersion(session), prepared.Request, StringComparison.Ordinal))
        {
            return false;
        }
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "INSERT INTO history_checkpoints(id,sequence,created_at,payload,raw_length,hash,compressed,delete_at) VALUES($id,$sequence,$time,$data,$length,$hash,0,$delete)";
        command.Parameters.AddWithValue("$id", Guid.CreateVersion7(prepared.CreatedAt).ToString("N"));
        command.Parameters.AddWithValue("$sequence", prepared.Sequence);
        command.Parameters.AddWithValue("$time", prepared.CreatedAt.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$data", prepared.Payload);
        command.Parameters.AddWithValue("$length", prepared.Payload.Length);
        command.Parameters.AddWithValue("$hash", prepared.Hash);
        object deleteAt = DBNull.Value;
        if (prepared.Days is int days)
        {
            deleteAt = prepared.CreatedAt.AddDays(days).ToUnixTimeSeconds();
        }
        command.Parameters.AddWithValue("$delete", deleteAt);
        command.ExecuteNonQuery();
        if (prepared.Request is not null)
        {
            RepositoryDocument completed = new();
            RepositoryCheckpointRequest.Set(completed, false);
            session.Save(completed);
        }
        cancellationToken.ThrowIfCancellationRequested();
        session.Commit();
        return true;
    }

    /// <summary>取込みのたびに更新される要求の版です。従来の固定版もそのまま照合します。</summary>
    /// <returns>未処理の要求がなければ null です。</returns>
    private static string? RequestVersion(SqliteSession session)
    {
        DurableEntry? entry = session.Read<DurableEntry>("entry", DurableRepository.GetAddress(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key));
        return entry?.Value?.Json.ValueKind == System.Text.Json.JsonValueKind.True ? entry.Version
                                                                                   : null;
    }

    /// <summary>同じ確定件数・同じ秒に別の保守で追加された基準点も識別します。</summary>
    /// <returns>最後に挿入した基準点の ID です。</returns>
    private static string? LastStored(SqliteSession session)
    {
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT id FROM history_checkpoints ORDER BY rowid DESC LIMIT 1";
        return command.ExecuteScalar() as string;
    }

    /// <summary>読取り時のデータベース、直前の基準点、取込要求と保存する本文を対応付けます。</summary>
    internal sealed record Prepared(Guid Epoch, string? Head, string? Request, long Sequence, DateTimeOffset CreatedAt, int? Days, byte[] Payload, string Hash);

    /// <summary>基準点自身にも保持設定を適用し、最新と一つ前の復旧基準は残します。</summary>
    internal static void Maintain(string path, DataRetentionSettings policy, DateTimeOffset now)
    {
        if (Retain(path, policy, now) is { } id && Compress(path, id) is { } compressed)
        {
            _ = StoreCompressed(path, compressed);
        }
    }

    /// <summary>期限の適用と削除を一緒に確定し、圧縮する基準点は ID だけを選びます。</summary>
    /// <returns>今回圧縮する基準点がなければ null です。</returns>
    internal static string? Retain(string path, DataRetentionSettings policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqliteSession session = new(path);
        using SqliteCommand command = session.HistoryCommand();
        RetentionWindow retention = policy.Window(ERetentionCategory.Snapshots);
        DateTimeOffset boundary = HistoryRetentionPolicy.Boundary(policy, now);

        // 本文の大きい行は候補だけを読み、期限変更のない周期では被覆索引内で確認を完了します。
        command.CommandText = """
            UPDATE history_checkpoints SET delete_at=CASE WHEN $days IS NULL THEN NULL
              WHEN $existing=1 THEN created_at+$days*86400 WHEN delete_at IS NULL THEN NULL
              ELSE MAX(delete_at,created_at+$days*86400) END
            WHERE id IN (SELECT id FROM history_checkpoints INDEXED BY history_checkpoint_retention
              WHERE ($days IS NULL AND delete_at IS NOT NULL)
              OR ($days IS NOT NULL AND $existing=1 AND (delete_at IS NULL OR delete_at<>created_at+$days*86400))
              OR ($days IS NOT NULL AND $existing=0 AND delete_at<created_at+$days*86400));
            """;
        object totalDays = DBNull.Value;
        if (retention.TotalDays is int finiteDays)
        {
            totalDays = finiteDays;
        }
        command.Parameters.AddWithValue("$days", totalDays);
        command.Parameters.AddWithValue("$existing", policy.ApplyToExisting);
        command.ExecuteNonQuery();
        if (retention.TotalDays is not null)
        {
            command.CommandText = "DELETE FROM history_checkpoints WHERE delete_at<$before AND id NOT IN (SELECT id FROM history_checkpoints ORDER BY sequence DESC,created_at DESC,rowid DESC LIMIT 2)";
            command.Parameters.AddWithValue("$before", boundary.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        command.CommandText = "SELECT id FROM history_checkpoints WHERE compressed=0 AND created_at<$raw ORDER BY created_at LIMIT 1";
        command.Parameters.AddWithValue("$raw", boundary.AddDays(-retention.RawDays).ToUnixTimeSeconds());
        string? id = command.ExecuteScalar() as string;
        cancellationToken.ThrowIfCancellationRequested();
        session.Commit();
        return id;
    }

    /// <summary>取込みで変わる現在値は参照せず、保存済みの基準点一件を検証し、書込み取引の外で圧縮します。</summary>
    /// <returns>ほかの保守ですでに削除・圧縮された場合は null です。</returns>
    internal static Compressed? Compress(string path, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] data;
        string hash;
        int length;
        using (SqliteSession session = new(path, write: false))
        using (SqliteCommand command = session.HistoryCommand())
        {
            command.CommandText = "SELECT payload,raw_length,hash FROM history_checkpoints WHERE id=$id AND compressed=0";
            command.Parameters.AddWithValue("$id", id);
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }
            data = (byte[])reader.GetValue(0);
            length = reader.GetInt32(1);
            hash = reader.GetString(2);
        }
        _ = HistoryCheckpointCodec.Decode(data, length, hash, false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(id, length, hash, HistoryCheckpointCodec.Compress(data));
    }

    /// <summary>圧縮中に削除された行を再作成せず、同じ非圧縮本文が残っている場合だけ置き換えます。</summary>
    /// <returns>今回の保守で圧縮済みに変更したかどうかです。</returns>
    internal static bool StoreCompressed(string path, Compressed compressed, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqliteSession session = new(path);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "UPDATE history_checkpoints SET payload=$data,compressed=1 WHERE id=$id AND compressed=0 AND raw_length=$length AND hash=$hash";
        command.Parameters.AddWithValue("$id", compressed.Id);
        command.Parameters.AddWithValue("$data", compressed.Payload);
        command.Parameters.AddWithValue("$length", compressed.Length);
        command.Parameters.AddWithValue("$hash", compressed.Hash);
        bool changed = command.ExecuteNonQuery() == 1;
        cancellationToken.ThrowIfCancellationRequested();
        session.Commit();
        return changed;
    }

    /// <summary>更新対象を照合するため、圧縮前の長さとハッシュを保持します。</summary>
    internal sealed record Compressed(string Id, int Length, string Hash, byte[] Payload);

    /// <summary>大きい本文を展開せず、基準点の区間と容量を列挙します。</summary>
    /// <returns>新しい順の有限な基準点一覧です。</returns>
    internal static HistoryCheckpointInfo[] List(string path)
    {
        using SqliteSession session = new(path, write: false);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT id,sequence,created_at,compressed,length(payload),raw_length FROM history_checkpoints ORDER BY sequence DESC,created_at DESC,rowid DESC LIMIT 100";
        List<HistoryCheckpointInfo> result = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new(reader.GetString(0), reader.GetInt64(1), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)), reader.GetInt32(3) != 0, reader.GetInt64(4), reader.GetInt64(5)));
        }
        return result.ToArray();
    }
}
