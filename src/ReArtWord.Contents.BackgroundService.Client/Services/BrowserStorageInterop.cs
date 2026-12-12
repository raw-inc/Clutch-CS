using Microsoft.JSInterop;

namespace ReArtWord.Contents.BackgroundService.Client.Services;

/// <summary>画面の破棄と重なった切断だけを取消しとして扱い、保存失敗は送信可否を判断する呼出元に返します。</summary>
// 抑制理由: 画面が取り消した処理に限り、切断時の例外を元のトークン付きの取消しに変換します。
[System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW333", Justification = "画面の破棄による切断と保存失敗を呼出元で区別するためです。")]
internal static class BrowserStorageInterop
{
    /// <summary>ブラウザーから保存値または操作結果を受け取ります。</summary>
    /// <returns>JavaScript が返した値です。</returns>
    internal static async ValueTask<T> InvokeAsync<T>(IJSRuntime script, string identifier, object?[] arguments, CancellationToken cancellationToken = default)
    {
        try
        {
            return await script.InvokeAsync<T>(identifier, cancellationToken, arguments).ConfigureAwait(false);
        }
        catch (JSDisconnectedException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, exception, cancellationToken);
        }
    }

    /// <summary>書き込み先が処理を終えるまで待ちます。</summary>
    /// <returns>ブラウザーでの処理の完了です。</returns>
    internal static async ValueTask InvokeVoidAsync(IJSRuntime script, string identifier, object?[] arguments, CancellationToken cancellationToken = default)
    {
        try
        {
            await script.InvokeVoidAsync(identifier, cancellationToken, arguments).ConfigureAwait(false);
        }
        catch (JSDisconnectedException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, exception, cancellationToken);
        }
    }
}
