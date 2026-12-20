using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;

/// <summary>共通設定の保存版と有効版を、内容を確認できるスナップショットに結び付けます。</summary>
internal static class OperationalSnapshotEvidence
{
    /// <summary>設定変更の未適用期間は、最新の保存版だけでは参加先で有効版を確認できません。</summary>
    /// <returns>保存版と有効版を確認するために必要な、各版につき最大一件の保存キーです。</returns>
    internal static IEnumerable<string> Select(Func<string, DurableEntry?> read, IEnumerable<SnapshotRecord> newestFirst)
    {
        string id = ClusterConfigurationStore.Id;
        string? saved = Revision(read(DurableRepository.GetAddress(ClusterConfigurationStore.SavedScope, id)), true);
        string? active = Revision(read(DurableRepository.GetAddress(ClusterConfigurationStore.ActivationScope, id)), false);
        if (active is null && saved is null)
        {
            yield break;
        }

        // 旧版で保存時の記録が既に整理されていれば、後の取得時点で有効だった同じ版を使います。
        string? fallback = null;
        foreach (SnapshotRecord item in newestFirst)
        {
            ClusterOperationalState? state = Verified(item);
            bool keep = Consume(state?.Saved, ref saved);
            keep |= Consume(state?.Saved, ref active);
            if (keep)
            {
                yield return item.Id;
                if (active is null && saved is null)
                {
                    yield break;
                }
            }
            if (active is not null && fallback is null && Matches(state?.Effective, active))
            {
                fallback = item.Id;
            }
        }
        if (active is not null && fallback is not null)
        {
            yield return fallback;
        }
    }

    /// <summary>保守のために設定全体を復元せず、対象の版だけを読み取ります。</summary>
    /// <returns>共有記録が参照する版です。</returns>
    private static string? Revision(DurableEntry? entry, bool saved)
    {
        if (entry?.Value?.Json is not { ValueKind: JsonValueKind.Object } json)
        {
            return null;
        }
        if (saved && (!json.TryGetProperty(nameof(ClusterConfigurationStored.Snapshot), out json) || json.ValueKind != JsonValueKind.Object))
        {
            return null;
        }
        if (json.TryGetProperty(nameof(ClusterOperationalSnapshot.Revision), out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }
        return null;
    }

    /// <summary>同じ版に対応する取得記録は最新の一件だけを保護します。</summary>
    /// <returns>今回初めて対象の版を確認できたかどうかです。</returns>
    private static bool Consume(ClusterOperationalSnapshot? snapshot, ref string? revision)
    {
        if (revision is null || !Matches(snapshot, revision))
        {
            return false;
        }
        revision = null;
        return true;
    }

    /// <summary>対象と本文の検査に通らない記録や、離脱先だけで取得した記録は共有版の証拠にしません。</summary>
    /// <returns>確認できた共通設定の記録です。</returns>
    internal static ClusterOperationalState? Verified(SnapshotRecord item)
    {
        if (item.Kind != ESnapshotKind.Configuration || item.LocalOnly || item.Value is null || !string.Equals(item.TargetId, ClusterConfigurationStore.Id, StringComparison.Ordinal)
            || !string.Equals(item.Hash, ContractJson.Hash(item.Value), StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            return item.Value.Json.Deserialize<ClusterOperationalState>(ContractJson.Options);
        }
        catch (JsonException)
        {
            // 読み取れない一件で、別の有効な取得記録の照合を打ち切りません。
            return null;
        }
    }

    /// <summary>版名だけでなく、実際の設定内容が採用対象と一致することを確認します。</summary>
    /// <returns>検証済みの同じ版かどうかです。</returns>
    internal static bool Matches(ClusterOperationalSnapshot? snapshot, string revision) => snapshot?.Settings is not null
        && string.Equals(snapshot.Revision, revision, StringComparison.Ordinal)
        && string.Equals(ContractJson.Hash(snapshot.Settings), revision, StringComparison.Ordinal)
        && ClusterConfigurationValidation.Validate(snapshot.Settings).Count == 0;
}
