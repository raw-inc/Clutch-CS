using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>同名 Peer の起動試験で、起動準備と生存通知の受信を別々に監視します。</summary>
internal sealed class PeerAdmissionWatch(string role) : IDisposable
{
    // PeerClusterTests の実通信の監視上限です。DB 作成や別の Peer の起動時間は含めません。
    internal static TimeSpan Limit => TimeSpan.FromSeconds(12);
    private readonly CancellationTokenSource deadline = new();
    private string phase = "保存先の初期化と参加準備";

    /// <summary>起動途中で期限が切れた場合に、実体と最後に到達した段階を報告します。</summary>
    /// <returns>参加可否が決まるまでの起動処理です。</returns>
    internal Task StartAsync(PeerCluster peer, CancellationToken cancellationToken = default)
    {
        return MonitorAsync(peer, peer.StartAsync, cancellationToken);
    }

    /// <summary>試験が準備確認を止めている間は、相手の起動を相手自身の期限で監視します。</summary>
    internal void PauseForOtherPeer() => deadline.CancelAfter(Timeout.InfiniteTimeSpan);

    /// <summary>実際に同名の通知を検出するまで、準備完了を返しません。</summary>
    /// <returns>後発側が自分の実体を競合と判断したことを確認します。</returns>
    internal async Task ObserveConflictAsync(PeerCluster peer, CancellationToken cancellationToken = default)
    {
        phase = "通常参加前の同名通知の受信";
        await MonitorAsync(peer, async token =>
        {
            while (peer.GetPeers().Single().Status != EPeerStatus.Conflict)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        ResumeAdmission();
    }

    /// <summary>同名通知の受信後、通常参加を拒否する処理にも独立した監視期限を設けます。</summary>
    internal void ResumeAdmission()
    {
        phase = "同名通知を受信した後の参加判定";
        deadline.CancelAfter(Limit);
    }

    /// <summary>期限を過ぎた時点の参加状態を残します。</summary>
    /// <returns>現在の段階が完了するまでの待機です。</returns>
    private async Task MonitorAsync(PeerCluster peer, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        deadline.CancelAfter(Limit);
        using CancellationTokenSource stage = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        OperationCanceledException expired;
        try
        {
            await work(stage.Token).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            expired = error;
        }
        throw new TimeoutException($"{role} ({peer.LocalInstanceId}): {phase}が完了しませんでした。状態: {peer.GetPeers().Single().Status}", expired);
    }

    /// <summary>試験専用の監視タイマーを破棄します。</summary>
    public void Dispose() => deadline.Dispose();
}
