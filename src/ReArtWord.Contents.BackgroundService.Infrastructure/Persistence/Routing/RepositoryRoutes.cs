using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Runtime.State;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;

/// <summary>設定の整合群を同じ用途にまとめ、物理媒体を解決します。</summary>
internal sealed class RepositoryRoutes
{
    private static readonly string[] configurationPrefixes = ["workflow.history:", "snapshot.", "cluster.operational", "trace:", "cluster:configuration-", "cluster:snapshot-"];
    private static readonly string[] configurationScopes = ["workflows", "workflow.activation", "snapshots", "secrets", "configuration"];
    private static readonly string[] runtimePrefixes = ["workflow:", "execution:", "file:", "cluster:replication-", "cluster:operations"];
    private static readonly string[] runtimeScopes = ["manual-runs", "updates", NodeStateScope.Cluster, History.ScheduleCursorEvidence.Scope];
    private static readonly string[] processNames = ["processDefinitions", "processStates", "processSchedules", "processGroups", "processGroupStates", "processGroupMembers"];
    private static readonly string[] diagnosticNames = ["resources", "log-index", "log-forward"];
    private static readonly string[] configurationNames = ["effective", "operational-effective", "trace-operations", "snapshot-draft-requests", "detached-workflows", "detached-snapshots"];

    private readonly PersistenceOptions options;
    private readonly string peerPrefix;

    /// <summary>検証済みの不変設定と媒体実体を受け取ります。</summary>
    internal RepositoryRoutes(string peerId, PersistenceOptions options, IReadOnlyDictionary<EStorageBackend, IDurableRepository> stores)
    {
        this.options = options;
        peerPrefix = "peer:" + peerId + ":";
        Stores = stores;
        EStorageBackend configuration = options.Purposes?.GetValueOrDefault(EStoragePurpose.Configuration, options.DefaultBackend) ?? options.DefaultBackend;
        EStorageBackend runtime = options.Purposes?.GetValueOrDefault(EStoragePurpose.Runtime, options.DefaultBackend) ?? options.DefaultBackend;
        SharedStores = new[] { options.DefaultBackend, configuration, runtime }.Distinct().Select(backend => stores[backend]).ToArray();
    }

    /// <summary>同じバックエンドを重複して作成しない媒体集合です。</summary>
    internal IReadOnlyDictionary<EStorageBackend, IDurableRepository> Stores
    {
        get;
    }

    /// <summary>共有スコープを持ち得る媒体だけを一実体につき一度確認します。</summary>
    internal IReadOnlyList<IDurableRepository> SharedStores
    {
        get;
    }

    /// <summary>ローカルrouting情報と未分類用途の保存先です。</summary>
    internal EStorageBackend Default => options.DefaultBackend;

    /// <summary>用途の設定値または既存defaultを取得します。</summary>
    /// <returns>このPeerの物理媒体です。</returns>
    internal EStorageBackend Backend(string scope)
    {
        EStoragePurpose? purpose = Purpose(scope);
        if (purpose.HasValue && options.Purposes?.TryGetValue(purpose.Value, out EStorageBackend configured) == true)
        {
            return configured;
        }
        return Default;
    }

    /// <summary>因果索引は既定の保存先ではなく、対象の設定と同じ媒体に保存されます。</summary>
    /// <returns>指定項目を読み取る保存先です。</returns>
    internal IDurableRepository ReadStore(string scope, string key)
    {
        string prefix = "entry:";
        if (string.Equals(scope, RepositoryCausality.Scope, StringComparison.Ordinal) && key.StartsWith(prefix, StringComparison.Ordinal)
            && JsonSerializer.Deserialize<string[]>(key.AsSpan(prefix.Length)) is [string target, _])
        {
            return Stores[Backend(target)];
        }
        return Stores[Backend(scope)];
    }

    /// <summary>補正の監査記録は、既定の媒体ではなく元の操作と同じ取引に保存します。</summary>
    /// <returns>共有データの保存先をまたいで確認する必要があるかどうかです。</returns>
    internal bool IsSplitAudit(string scope)
        => 1 < SharedStores.Count && string.Equals(scope, Receipts.ReceiptReconciliation.AuditScope, StringComparison.Ordinal);

    /// <summary>履歴整理で所有情報がなくなった後も、操作 ID で補正記録を探せます。</summary>
    /// <returns>元の保存先に残っている監査記録です。</returns>
    internal async Task<DurableEntry?> ReadAuditAsync(string key, CancellationToken cancellationToken = default)
    {
        foreach (IDurableRepository store in SharedStores)
        {
            DurableEntry? entry = await store.ReadAsync(Receipts.ReceiptReconciliation.AuditScope, key, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>用途ごとの保存先にある監査記録をまとめて読みます。</summary>
    /// <returns>補正した操作の一覧です。</returns>
    internal async Task<IReadOnlyList<DurableEntry>> ListAuditsAsync(CancellationToken cancellationToken = default)
    {
        List<DurableEntry> entries = [];
        foreach (IDurableRepository store in SharedStores)
        {
            entries.AddRange(await store.ListAsync(Receipts.ReceiptReconciliation.AuditScope, cancellationToken).ConfigureAwait(false));
        }
        return entries;
    }

    /// <summary>一取引が一つの原子媒体で完了できるか確認します。</summary>
    /// <returns>単一媒体、または跨媒体のnullです。</returns>
    internal EStorageBackend? Select(IEnumerable<string> scopes)
    {
        EStorageBackend[] selected = scopes.Select(Backend).Distinct().ToArray();
        if (selected.Length == 0)
        {
            return Default;
        }
        if (selected.Length == 1)
        {
            return selected[0];
        }
        return null;
    }

    /// <summary>共有スコープとPeerローカルスコープを同じ用途意味に分類します。</summary>
    /// <returns>既存defaultを使う未分類ではnullです。</returns>
    private EStoragePurpose? Purpose(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (configurationScopes.Contains(scope, StringComparer.Ordinal) || configurationPrefixes.Any(prefix => scope.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return EStoragePurpose.Configuration;
        }
        if (runtimeScopes.Contains(scope, StringComparer.Ordinal) || runtimePrefixes.Any(prefix => scope.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return EStoragePurpose.Runtime;
        }
        if (scope.StartsWith(peerPrefix, StringComparison.Ordinal))
        {
            string name = scope[peerPrefix.Length..];
            if (processNames.Contains(name, StringComparer.Ordinal))
            {
                return EStoragePurpose.Processes;
            }
            if (diagnosticNames.Contains(name, StringComparer.Ordinal))
            {
                return EStoragePurpose.Diagnostics;
            }
            string detachedHistory = "detached-history:";
            if (configurationNames.Contains(name, StringComparer.Ordinal) || name.StartsWith(detachedHistory, StringComparison.Ordinal))
            {
                return EStoragePurpose.Configuration;
            }
            return EStoragePurpose.Runtime;
        }
        return null;
    }
}
