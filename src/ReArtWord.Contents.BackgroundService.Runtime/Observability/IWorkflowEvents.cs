using ReArtWord.Contents.BackgroundService.Contracts.Observability;

namespace ReArtWord.Contents.BackgroundService.Runtime.Observability;

/// <summary>観測した事象の配信と購読を提供します。</summary>
public interface IWorkflowEvents
{
    /// <summary>購読先がないと確認できた通知だけを省略し、件数を記録します。</summary>
    /// <returns>通知にしか使わない値を生成せずに済む場合は true です。</returns>
    public bool TrySkipUnobserved() => false;

    /// <summary>最初の読取りを開始した後、送信元が通知を再開するまで待ちます。</summary>
    /// <returns>待受開始を報告できる時点です。</returns>
    public ValueTask ConfirmSubscriptionAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>新しい事象を購読者へ通知します。</summary>
    /// <returns>受付の完了です。</returns>
    public ValueTask PublishAsync(WorkflowEvent item, CancellationToken cancellationToken = default);

    /// <summary>事象を購読します。個別条件は購読側で評価します。</summary>
    /// <returns>購読開始以降の事象です。</returns>
    public IAsyncEnumerable<WorkflowEvent> SubscribeAsync(CancellationToken cancellationToken = default);
}
