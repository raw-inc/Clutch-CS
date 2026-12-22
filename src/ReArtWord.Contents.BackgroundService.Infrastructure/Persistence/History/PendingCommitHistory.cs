using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>確定時に競合した操作と、その後の版をつなぐ履歴だけを期限整理から除きます。</summary>
internal sealed class PendingCommitHistory(Func<Guid, DurableReceipt?> read)
{
    private readonly Dictionary<(string Scope, string Key, string Version), bool> required = [];

    /// <summary>同じ保存先の期限整理中だけ照合結果を共有し、次の保守では確定結果を読み直します。</summary>
    /// <returns>どれか一つのキーでも確認待ちの操作にさかのぼる場合は true です。</returns>
    internal bool Required(DurableReceipt receipt)
    {
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            return false;
        }
        foreach (DurableEntry entry in receipt.Entries)
        {
            if (!DurableRepository.IsShared(entry.Scope))
            {
                continue;
            }
            (string Scope, string Key, string Version) identity = (entry.Scope, entry.Key, entry.Version);
            if (!required.TryGetValue(identity, out bool keep))
            {
                keep = HasUnconfirmedAncestor(entry);
                required[identity] = keep;
            }
            if (keep)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>解消版は複数の親を持つため、先頭以外に元操作がある場合も調べます。</summary>
    /// <returns>対象キーと版が一致する元の未確認結果が見つかったかどうかです。</returns>
    private bool HasUnconfirmedAncestor(DurableEntry entry)
    {
        if (entry.ParentVersion is null && entry.MergedVersions is null)
        {
            return false;
        }
        string format = "N";
        HashSet<string> visited = new(StringComparer.Ordinal);
        Queue<DurableEntry> pending = new([entry]);
        while (pending.TryDequeue(out DurableEntry? current))
        {
            foreach (string version in (current.MergedVersions ?? []).Append(current.ParentVersion).OfType<string>())
            {
                if (!visited.Add(version) || !Guid.TryParseExact(version, format, out Guid id))
                {
                    continue;
                }
                if (required.TryGetValue((entry.Scope, entry.Key, version), out bool keep))
                {
                    if (keep)
                    {
                        return true;
                    }
                    continue;
                }
                DurableReceipt? parent = read(id);
                if (parent is null || parent.OperationId != id)
                {
                    continue;
                }
                foreach (DurableEntry change in parent.Entries)
                {
                    if (!string.Equals(change.Scope, entry.Scope, StringComparison.Ordinal) || !string.Equals(change.Key, entry.Key, StringComparison.Ordinal)
                        || !string.Equals(change.Version, version, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (PreparedCommit.IsConflict(parent))
                    {
                        return true;
                    }
                    if (parent.Outcome == EOutcome.Succeeded)
                    {
                        pending.Enqueue(change);
                    }
                }
            }
        }
        return false;
    }
}
