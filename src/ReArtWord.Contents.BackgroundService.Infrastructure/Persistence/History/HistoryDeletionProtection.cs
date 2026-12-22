using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>圧縮後も参照できる結果は、本文を削除する直前に現役の操作からの参照を確認します。</summary>
internal sealed class HistoryDeletionProtection
{
    private static string Save => "cluster:configuration-operations:save";
    private static string Resolve => "cluster:configuration-operations:detached.resolve";
    private readonly FileRequestHistory files;
    private readonly PendingCommitHistory commits;
    private readonly Lazy<HashSet<string>> integrations;
    private readonly Lazy<string[]> scheduleScopes;
    private readonly Func<string, DurableEntry?> read;

    /// <summary>一度の整理で複数の保存結果を扱っても、保留一覧は同じ取引で一度だけ読みます。</summary>
    internal HistoryDeletionProtection(SqliteSession session, JsonFileRepository? runtime)
    {
        files = new(session, runtime);
        commits = new(id => session.Read<DurableReceipt>("receipt", id.ToString("N"), remember: false));
        integrations = new(() => References(LocalScopes(session, ":detached-workflows").SelectMany(scope => session.List<DurableEntry>("entry", scope))));
        scheduleScopes = new(() => LocalScopes(session, UpdateScheduleStore.ScopeSuffix));
        read = address => session.Read<DurableEntry>("entry", address);
    }

    /// <summary>JSON でも通常の保存と離脱中の編集は同じ設定用の文書にあります。</summary>
    internal HistoryDeletionProtection(RepositoryDocument document, SqliteRepository? runtime)
    {
        files = new(document, runtime);
        commits = new(id => JsonHistoryAccess.Receipt(document, id));
        integrations = new(() => References(document.Entries.Values));
        scheduleScopes = new(() => document.Entries.Values.Select(entry => entry.Scope)
            .Where(scope => scope.StartsWith("peer:", StringComparison.Ordinal) && scope.EndsWith(UpdateScheduleStore.ScopeSuffix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray());
        read = address => document.Entries.GetValueOrDefault(address);
    }

    /// <summary>操作単体で完了していても、その結果を待つ側が確認を終えるまでは削除しません。</summary>
    /// <returns>保留中の処理が参照している行かどうかです。</returns>
    internal bool Required(HistoryRow row)
    {
        // 圧縮後も親版は照合できますが、本文を削除すると操作 ID だけでは祖先関係を復元できません。
        string receipt = "receipt", local = "local";
        if (string.Equals(row.Kind, receipt, StringComparison.Ordinal) && !string.Equals(row.Scope, local, StringComparison.Ordinal)
            && commits.Required(JsonSerializer.Deserialize<DurableReceipt>(row.Payload)!))
        {
            return true;
        }
        if (string.Equals(row.Scope, Save, StringComparison.Ordinal) || string.Equals(row.Scope, Resolve, StringComparison.Ordinal))
        {
            return integrations.Value.Contains(row.Key);
        }
        string updates = "updates";
        if (string.Equals(row.Scope, updates, StringComparison.Ordinal))
        {
            return AwaitingUpdate(row.Key);
        }
        return files.Required(row);
    }

    /// <summary>予約の変更 ID ではなく、更新本体の ID で照合します。過去の予約の配布情報は読み込みません。</summary>
    /// <returns>実行結果を取り込んでいない予約が残る場合は、その結果を保護します。</returns>
    private bool AwaitingUpdate(string address)
    {
        if (JsonSerializer.Deserialize<string[]>(address) is not [_, string key])
        {
            return true;
        }
        foreach (string scope in scheduleScopes.Value)
        {
            if (read(DurableRepository.GetAddress(scope, key))?.Value is not { } schedule)
            {
                continue;
            }
            if (!HistoryJson.TryGet(schedule.Json, nameof(ScheduledUpdate.State), out JsonElement saved)
                || !Enum.TryParse(saved.ToString(), ignoreCase: true, out EUpdateScheduleState state)
                || !Enum.IsDefined(state) || UpdateScheduleStore.AwaitsResult(state))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>対象の履歴があるときだけ、同じ取引内で参照元の保存領域を列挙します。</summary>
    /// <returns>該当する Peer 固有の保存領域です。</returns>
    private static string[] LocalScopes(SqliteSession session, string suffix)
    {
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT DISTINCT scope FROM records WHERE kind='entry' AND scope GLOB $pattern";
        command.Parameters.AddWithValue("$pattern", "peer:*" + suffix);
        List<string> scopes = [];
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                scopes.Add(reader.GetString(0));
            }
        }
        return scopes.ToArray();
    }

    /// <summary>編集保護で保存を開始できなかった場合、未実行の証拠は統合要求の結果にしか残りません。</summary>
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
