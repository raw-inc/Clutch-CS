using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;

/// <summary>操作履歴の本文がなくても、同じ設定のどの版から分岐したかを確認するための記録です。</summary>
/// <param name="Entry">比較元の設定とその版です。</param>
/// <param name="Clock">この版を確定した時点の書き込み元ごとの位置です。</param>
/// <param name="Hash">版と内容、確定位置の対応を検査する値です。</param>
public sealed record ConfigurationMergeBase(DurableEntry Entry, string Clock, string Hash)
{
    /// <summary>三者比較を行う保存版と有効版に限定します。履歴やスナップショット自体に比較元は付けません。</summary>
    /// <returns>比較元を保持する項目かどうかです。</returns>
    internal static bool Supports(string scope) => scope is "workflows" or "workflow.activation" or "cluster.operational" or "cluster.operational.activation";

    /// <summary>親版を置き換える取引で、別の Peer が編集を始めた可能性のある版を引き継ぎます。</summary>
    /// <returns>同じ書き込み元で編集を繰り返しても本文を世代ごとに増やさない比較元の集合です。</returns>
    internal static IReadOnlyList<ConfigurationMergeBase>? Capture(DurableEntry parent, RepositoryCausalEntry? previous, string nextClock)
    {
        string before = previous?.Clock ?? CausalClock.Legacy(parent);
        SortedDictionary<string, long> next = CausalClock.Read(nextClock);
        List<ConfigurationMergeBase> bases = [];
        HashSet<string> covered = new(StringComparer.Ordinal);

        // 分断後に片側で更新された書き込み元の位置は、反対側では分断時の値のままです。
        // その位置になった最初の版を残せば、分断中に両者が何度編集しても比較元をたどれます。
        foreach (ConfigurationMergeBase item in previous?.MergeBases ?? [])
        {
            if (item is null || !item.Matches(parent.Scope, parent.Key))
            {
                continue;
            }
            bool needed = false;
            foreach ((string origin, long position) in CausalClock.Read(item.Clock))
            {
                if (next.GetValueOrDefault(origin) == position)
                {
                    needed |= covered.Add(origin);
                }
            }
            if (needed)
            {
                bases.Add(item);
            }
        }
        if (CausalClock.Read(before).Any(pair => next.GetValueOrDefault(pair.Key) == pair.Value && !covered.Contains(pair.Key)))
        {
            bases.Add(new(parent, before, ContractJson.Hash(new { Entry = parent, Clock = before })));
        }
        if (bases.Count == 0)
        {
            return null;
        }
        return bases;
    }

    /// <summary>別項目の記録や内容が変わった記録を比較元として使いません。</summary>
    /// <returns>保存時と同じ項目・本文・因果位置かどうかです。</returns>
    internal bool Matches(string scope, string key) => Entry is not null && !string.IsNullOrWhiteSpace(Clock)
        && string.Equals(Entry.Scope, scope, StringComparison.Ordinal) && string.Equals(Entry.Key, key, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(Entry.Version) && string.Equals(Hash, ContractJson.Hash(new { Entry, Clock }), StringComparison.Ordinal);
}
