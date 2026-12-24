using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;

namespace ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;

/// <summary>予約時に確認した更新入力と、開始時刻・遅延許容範囲です。</summary>
/// <param name="StartAt">offset付きの絶対日時です。</param>
/// <param name="MaximumDelaySeconds">起点が停止・保留中の場合に開始を許す猶予秒数です。</param>
/// <param name="Update">予約全体を通じて同じOperationIdで追跡する更新要求です。</param>
public sealed record UpdateSchedulePlan(DateTimeOffset StartAt, int MaximumDelaySeconds, ClusterUpdateRequest Update)
{
    /// <summary>同じ更新 ID でも、対象 Peer や配布物などが予約と異なる結果は採用しません。</summary>
    /// <returns>予約時の更新要求と全項目が一致すれば true。</returns>
    public bool Matches(ClusterUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return string.Equals(ContractJson.Hash(request), ContractJson.Hash(Update), StringComparison.Ordinal);
    }
}
