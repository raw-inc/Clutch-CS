using ReArtWord.Contents.BackgroundService.Contracts.Observability;

namespace ReArtWord.Contents.BackgroundService.Runtime.Observability;

/// <summary>観測通知の障害で、既に確認できた処理結果を変更しないための境界です。</summary>
public static class WorkflowEventBoundary
{
    /// <summary>購読需要を確認してから通知用の値を作り、業務結果やログ本体の保存とは分けます。</summary>
    /// <returns>作成・配信を省略した場合も、元の処理を続行します。</returns>
    public static async ValueTask PublishAsync(IWorkflowEvents? events, Func<WorkflowEvent> create, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        try
        {
            if (events is not null && !events.TrySkipUnobserved())
            {
                await events.PublishAsync(create(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 通知用の値を作れなくても、実行済みの処理を失敗にはしません。
        }
    }

    /// <summary>発行先があれば通知を試みます。欠落の表示は配信実装が担当します。</summary>
    /// <returns>今回の発行試行の完了。</returns>
    public static async ValueTask PublishAsync(IWorkflowEvents? events, WorkflowEvent item, CancellationToken cancellationToken = default)
    {
        if (events is null)
        {
            return;
        }
        try
        {
            await events.PublishAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 通知の成否を元の処理の成否へ読み替えません。
        }
    }
}
