using ReArtWord.Contents.BackgroundService.Contracts.Cluster;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>欠員中の稼働確認では、試験で停止した実体との転送だけを全員復帰後の確認に回します。</summary>
internal static class FailoverParticipation
{
    /// <summary>最新の理由だけでなく、全相手に残る同期エラーを照合します。</summary>
    /// <returns>現役の全実体と選出結果が一致し、未確認の相手を特定できたかどうかです。</returns>
    internal static bool Matches(FailoverCluster.Observation view, IReadOnlyDictionary<string, Guid> live, IReadOnlyDictionary<string, Guid> lastStarted,
        bool allowStoppedTransfers, bool waitingForConfirmation){
        if (view.State != EPeerStatus.Ready || view.Pending != 0 || view.ReadinessProblem is not null || live.Count == 0
            || !live.TryGetValue(view.Id, out Guid observer) || observer != view.Instance
            || !string.Equals(view.Owner, live.Keys.Min(StringComparer.Ordinal), StringComparison.Ordinal)
            || view.Peers.Count(peer => peer.Status == EPeerStatus.Ready) != live.Count
            || !live.All(item => view.Peers.Any(peer => peer.InstanceId == item.Value && peer.Status == EPeerStatus.Ready && string.Equals(peer.PeerId, item.Key, StringComparison.Ordinal))))
        {
            return false;
        }
        if (view.Peers.Any(peer => !live.ContainsKey(peer.PeerId) && peer.Status != EPeerStatus.Unavailable))
        {
            return false;
        }

        // 分断した保存試験の複製元だけは、元の参加者による確定待ちを実際に観測する必要があります。
        bool origin = view.Id is "a";
        if (waitingForConfirmation && origin)
        {
            return view.Problem is "Replication.RequiredAcknowledgementMissing";
        }
        if (view.Problem is null)
        {
            return view.Failures.Length == 0;
        }

        bool transfer = view.Problem is "Sync.TransferUnavailable";
        return allowStoppedTransfers && transfer && view.Failures.Length != 0 && view.Failures.All(failure =>
            failure.Reason is "Sync.TransferUnavailable" && !live.ContainsKey(failure.PeerId)
            && lastStarted.TryGetValue(failure.PeerId, out Guid stopped) && stopped == failure.InstanceId
            && view.Peers.Any(peer => peer.InstanceId == stopped && peer.Status == EPeerStatus.Unavailable && string.Equals(peer.PeerId, failure.PeerId, StringComparison.Ordinal)));
    }

    /// <summary>停止した相手の版との一致は求めず、残った全台の保存先で同じ共有版を確認します。</summary>
    /// <returns>取得漏れや空の版を一致と見なしません。</returns>
    internal static bool VersionsMatch(IReadOnlyList<string> versions, int participants)
        => versions.Count == participants && versions.Count != 0 && !string.IsNullOrEmpty(versions[0])
            && versions.All(version => string.Equals(version, versions[0], StringComparison.Ordinal));
}
