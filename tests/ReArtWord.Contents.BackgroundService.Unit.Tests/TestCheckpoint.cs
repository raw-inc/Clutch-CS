using Xunit.Sdk;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests;

/// <summary>処理を途中で止める試験で、停止位置に到達しないまま処理が終わった場合も検出します。</summary>
internal static class TestCheckpoint
{
    /// <summary>処理が先に終わった場合は、通知の期限を待たずにその結果を報告します。</summary>
    /// <returns>指定した位置への到達を確認するタスクです。</returns>
    internal static async Task WaitAsync<T>(Task signal, Task<T> operation, Func<T, string> describeFailure, CancellationToken cancellationToken = default)
    {
        if (!await ReachedAsync(signal, Task.WhenAny(signal, operation).WaitAsync(cancellationToken)).ConfigureAwait(false))
        {
            T result = await operation.ConfigureAwait(false);
            throw new XunitException(describeFailure(result));
        }
    }

    /// <summary>戻り値のない処理が先に終わった場合は、どの通知を待っていたかを報告します。</summary>
    /// <returns>指定した位置への到達を確認するタスクです。</returns>
    internal static Task WaitAsync(Task signal, Task operation, string checkpoint, CancellationToken cancellationToken = default)
        => CheckAsync(signal, Task.WhenAny(signal, operation).WaitAsync(cancellationToken), checkpoint);

    /// <summary>処理自体は止めず、通知を待つ時間だけを制限します。</summary>
    /// <returns>指定した位置への到達を確認するタスクです。</returns>
    internal static Task WaitAsync(Task signal, Task operation, string checkpoint, TimeSpan timeout)
        => CheckAsync(signal, Task.WhenAny(signal, operation).WaitAsync(timeout), checkpoint);

    /// <summary>処理が正常に終了していても、検証に必要な通知がなければ失敗とします。</summary>
    /// <returns>通知の確認です。</returns>
    private static async Task CheckAsync(Task signal, Task<Task> waiting, string checkpoint)
    {
        if (!await ReachedAsync(signal, waiting).ConfigureAwait(false))
        {
            throw new XunitException($"{checkpoint}の通知前に処理が終了しました。");
        }
    }

    /// <summary>呼び出し時にどちらも完了していれば、既に届いている通知を優先します。</summary>
    /// <returns>処理の終了より先に通知を受け取れたかどうかです。</returns>
    private static async Task<bool> ReachedAsync(Task signal, Task<Task> waiting)
    {
        Task first = await waiting.ConfigureAwait(false);
        await first.ConfigureAwait(false);
        return first == signal;
    }
}
