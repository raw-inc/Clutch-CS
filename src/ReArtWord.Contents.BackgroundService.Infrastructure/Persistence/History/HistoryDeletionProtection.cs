using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>圧縮後も参照できる結果は、本文を削除する直前に現役の操作からの参照を確認します。</summary>
internal sealed class HistoryDeletionProtection
{
    private static string Save => "cluster:configuration-operations:save";
    private static string Resolve => "cluster:configuration-operations:detached.resolve";
    private readonly FileRequestHistory files;
    private readonly Lazy<HashSet<string>> integrations;

    /// <summary>一度の整理で複数の保存結果を扱っても、保留一覧は同じ取引で一度だけ読みます。</summary>
    internal HistoryDeletionProtection(SqliteSession session, JsonFileRepository? runtime)
    {
        files = new(session, runtime);
        integrations = new(() => ReadIntegrations(session));
    }

    /// <summary>JSON でも通常の保存と離脱中の編集は同じ設定用の文書にあります。</summary>
    internal HistoryDeletionProtection(RepositoryDocument document, SqliteRepository? runtime)
    {
        files = new(document, runtime);
        integrations = new(() => References(document.Entries.Values));
    }

    /// <summary>編集保護で保存を開始できなかった場合、未実行の証拠は統合要求の結果にしか残りません。</summary>
    /// <returns>未解決の変更が参照する通常保存と統合要求の両方を保護します。</returns>
    internal bool Required(HistoryRow row)
    {
        if (string.Equals(row.Scope, Save, StringComparison.Ordinal) || string.Equals(row.Scope, Resolve, StringComparison.Ordinal))
        {
            return integrations.Value.Contains(row.Key);
        }
        return files.Required(row);
    }

    /// <summary>過去の操作を走査せず、各 Peer のローカル変更だけを取り出します。</summary>
    /// <returns>保留が参照する操作の保存キーです。</returns>
    private static HashSet<string> ReadIntegrations(SqliteSession session)
    {
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT DISTINCT scope FROM records WHERE kind='entry' AND scope GLOB 'peer:*:detached-workflows'";
        List<string> scopes = [];
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                scopes.Add(reader.GetString(0));
            }
        }
        return References(scopes.SelectMany(scope => session.List<DurableEntry>("entry", scope)));
    }

    /// <summary>再比較や破棄で参照が外れると、以前の結果も通常の保持期間で整理できます。</summary>
    /// <returns>完了済みのローカル変更を除いた参照先です。</returns>
    private static HashSet<string> References(IEnumerable<DurableEntry> entries)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        string suffix = ":detached-workflows", pendingKey = "Pending", integrationKey = "Integration", operationKey = "OperationId";
        foreach (DurableEntry entry in entries)
        {
            if (!entry.Scope.EndsWith(suffix, StringComparison.Ordinal) || entry.Value?.Json.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            JsonElement record = entry.Value.Json;
            if (HistoryJson.TryGet(record, pendingKey, out JsonElement pending) && pending.ValueKind == JsonValueKind.False
                || !HistoryJson.TryGet(record, integrationKey, out JsonElement integration) || integration.ValueKind != JsonValueKind.Object
                || !HistoryJson.TryGet(integration, operationKey, out JsonElement id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out Guid operation))
            {
                continue;
            }
            string key = operation.ToString("N");
            keys.Add(DurableRepository.GetAddress(Save, key));
            keys.Add(DurableRepository.GetAddress(Resolve, key));
        }
        return keys;
    }
}
