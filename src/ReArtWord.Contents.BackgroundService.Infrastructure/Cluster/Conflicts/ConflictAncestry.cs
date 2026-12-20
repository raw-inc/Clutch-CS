using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Conflicts;

/// <summary>保存された親関係だけから三者比較の元版を確認します。</summary>
internal static class ConflictAncestry
{
    /// <summary>全候補の共通祖先を確認し、欠損履歴から元値を推測しません。</summary>
    /// <returns>確認できた共通元版です。</returns>
    internal static async Task<DurableEntry?> FindAsync(IReadOnlyList<DurableEntry> candidates, IDurableRepository repository, CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0 || candidates.Any(item => !string.Equals(item.Scope, candidates[0].Scope, StringComparison.Ordinal)
            || !string.Equals(item.Key, candidates[0].Key, StringComparison.Ordinal)))
        {
            return null;
        }
        if (ConfigurationMergeBase.Supports(candidates[0].Scope))
        {
            DurableEntry? basis = await ReadBaseAsync(candidates, repository, cancellationToken).ConfigureAwait(false);
            if (basis is not null)
            {
                return basis;
            }
        }

        // 比較元を記録していない従来の版では、同じキーと版を保存した操作の結果をたどります。
        List<Dictionary<string, DurableEntry>> ancestors = [];
        foreach (DurableEntry candidate in candidates)
        {
            Dictionary<string, DurableEntry> entries = new(StringComparer.Ordinal);
            Queue<DurableEntry> pending = new([candidate]);
            while (pending.TryDequeue(out DurableEntry? entry))
            {
                if (!entries.TryAdd(entry.Version, entry))
                {
                    continue;
                }
                if (4096 < entries.Count)
                {
                    return null;
                }
                IEnumerable<string?> parents = (entry.MergedVersions ?? []).Cast<string?>().Append(entry.ParentVersion);
                foreach (string? parent in parents.Distinct(StringComparer.Ordinal))
                {
                    if (parent is null || entries.ContainsKey(parent) || !Guid.TryParse(parent, out Guid operation))
                    {
                        continue;
                    }
                    DurableReceipt? receipt = await repository.ReadReceiptAsync(operation, cancellationToken).ConfigureAwait(false);
                    if (receipt is not { Outcome: Contracts.Execution.EOutcome.Succeeded } || receipt.OperationId != operation)
                    {
                        continue;
                    }
                    DurableEntry? value = receipt.Entries.FirstOrDefault(item => string.Equals(item.Scope, entry.Scope, StringComparison.Ordinal) && string.Equals(item.Key, entry.Key, StringComparison.Ordinal) && string.Equals(item.Version, parent, StringComparison.Ordinal));
                    if (value is not null)
                    {
                        pending.Enqueue(value);
                    }
                }
            }
            ancestors.Add(entries);
        }

        // 二つの分岐をそれぞれ別の場所で統合した場合、前後関係のない共通祖先が複数残ることがあります。
        // 候補の列挙順で比較元を選ぶと片側の変更を落とすため、直近の共通祖先が一意な場合だけ採用します。
        DurableEntry[] common = ancestors[0].Values.Where(entry => ancestors.All(values => values.ContainsKey(entry.Version))).ToArray();
        HashSet<string> previous = common.SelectMany(entry => (entry.MergedVersions ?? []).Append(entry.ParentVersion).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        DurableEntry[] nearest = common.Where(entry => !previous.Contains(entry.Version)).Take(2).ToArray();
        if (nearest.Length != 1)
        {
            return null;
        }
        return nearest[0];
    }

    /// <summary>すべての候補が共有する最後の書き込み位置を求め、そこに一致する設定だけを比較元にします。</summary>
    /// <returns>どの候補にも含まれない変更や、さらに古い設定を比較元として代用しません。</returns>
    private static async Task<DurableEntry?> ReadBaseAsync(IReadOnlyList<DurableEntry> candidates, IDurableRepository repository, CancellationToken cancellationToken = default)
    {
        string scope = candidates[0].Scope, key = candidates[0].Key;
        DurableEntry? saved = await repository.ReadAsync(RepositoryCausality.Scope, RepositoryCausality.EntryKey(scope, key), cancellationToken).ConfigureAwait(false);
        HashSet<string> versions = candidates.Select(item => item.Version).ToHashSet(StringComparer.Ordinal);
        RepositoryCausalEntry[] branches = RepositoryCausality.ReadValue(saved?.Value?.Json, scope, key).Where(item => versions.Contains(item.Version)).ToArray();
        if (branches.Length != candidates.Count || !branches.Any(branch => 0 < branch.MergeBases?.Count))
        {
            return null;
        }

        // 分断後に片側だけで進んだ位置を除きます。壁時計や受信順は、編集の前後関係を示しません。
        SortedDictionary<string, long> common = CausalClock.Read(branches[0].Clock);
        foreach (RepositoryCausalEntry branch in branches.Skip(1))
        {
            SortedDictionary<string, long> clock = CausalClock.Read(branch.Clock);
            foreach (string origin in common.Keys.ToArray())
            {
                if (clock.TryGetValue(origin, out long position))
                {
                    common[origin] = Math.Min(common[origin], position);
                }
                else
                {
                    common.Remove(origin);
                }
            }
        }
        ConfigurationMergeBase? basis = null;
        foreach (ConfigurationMergeBase item in branches.SelectMany(branch => branch.MergeBases ?? []))
        {
            if (item is null || !item.Matches(scope, key) || !CausalClock.Read(item.Clock).SequenceEqual(common))
            {
                continue;
            }
            if (basis is not null && !string.Equals(basis.Hash, item.Hash, StringComparison.Ordinal))
            {
                return null;
            }
            basis = item;
        }
        return basis?.Entry;
    }
}
