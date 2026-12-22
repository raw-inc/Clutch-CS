using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

/// <summary>同じ文書の更新前後を比較し、取り除かれた準備と競合だけを削除します。</summary>
internal sealed class SqliteRemovalTracker(SqliteConnection connection, SqliteTransaction transaction)
{
    private readonly Dictionary<RepositoryDocument, OriginalKeys> originals = new(ReferenceEqualityComparer.Instance);

    /// <summary>更新用に読み込んだ時点のキーを、本文のコピーを作らずに控えます。</summary>
    internal void Track(RepositoryDocument document)
    {
        // 履歴保守では、基準点の作成や削除可否の判定で競合を参照し、同じ取引で保持情報だけを保存します。
        // 別の文書に候補や準備がないことは、競合の解消や予約の解放を意味しません。
        if (document.Prepared.Count != 0 || document.Conflicts.Count != 0)
        {
            originals.Add(document, new(document.Prepared.Keys.ToArray(), document.Conflicts.Select(Identity).ToArray()));
        }
    }

    /// <summary>準備の確定・中止に伴う予約の解放と、解消した競合の削除を元の取引に含めます。</summary>
    internal void Apply(RepositoryDocument document)
    {
        if (!originals.TryGetValue(document, out OriginalKeys? original))
        {
            return;
        }
        foreach (Guid removed in original.PreparedIds)
        {
            if (document.Prepared.ContainsKey(removed))
            {
                continue;
            }
            using SqliteCommand command = new("DELETE FROM records WHERE kind='prepared' AND key=$id; DELETE FROM reservations WHERE operation=$id;", connection, transaction);
            command.Parameters.AddWithValue("$id", removed.ToString("N"));
            command.ExecuteNonQuery();
        }
        foreach ((string scope, string key, string version) in original.Conflicts.Except(document.Conflicts.Select(Identity)))
        {
            using SqliteCommand command = new("DELETE FROM records WHERE kind='conflict' AND key=$key", connection, transaction);
            command.Parameters.AddWithValue("$key", DurableRepository.GetAddress(scope, key) + version);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>同じキーに複数の候補があるため、版まで区別します。</summary>
    /// <returns>競合行を特定する組み合わせです。</returns>
    private static (string Scope, string Key, string Version) Identity(DurableEntry entry) => (entry.Scope, entry.Key, entry.Version);

    /// <summary>更新で削除される可能性がある行の識別子です。</summary>
    private sealed record OriginalKeys(Guid[] PreparedIds, (string Scope, string Key, string Version)[] Conflicts);
}
