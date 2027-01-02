namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>同期コールバックを止めたまま実行状態を確認し、確認に失敗した場合も解放します。</summary>
internal sealed class BlockingCheckpoint : IDisposable
{
    // 反復制御の試験と同じく、来ない通知を待ち続けないための上限です。処理速度は検証しません。
    internal static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly ManualResetEvent entered = new(false);
    private readonly ManualResetEventSlim release = new();

    /// <summary>同期処理への到達を知らせ、観測側が解放するまで呼び出し元を止めます。</summary>
    internal void Hold()
    {
        entered.Set();
        release.Wait();
    }

    /// <summary>停止中のワーカーが使っているスレッドプールの空きを待たずに観測と解放を行います。</summary>
    /// <returns>最初の到達の有無と実行終了の通知を使って、解放前に確認した結果です。</returns>
    internal Task<T> ObserveAsync<T>(Task operation, Func<bool, WaitHandle, T> observe) => RunDedicated(() =>
    {
        try
        {
            WaitHandle finished = ((IAsyncResult)operation).AsyncWaitHandle;
            bool started = WaitHandle.WaitAny([entered, finished], Guard) == 0;
            return observe(started, finished);
        }
        finally
        {
            release.Set();
        }
    });

    /// <summary>同期的に待つ試験処理を、製品側のワーカーとは別のスレッドで実行します。</summary>
    /// <returns>専用スレッドで開始した処理です。</returns>
    internal static Task<T> RunDedicated<T>(Func<T> action)
        => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>処理と観測の終了後に、両者が使った待機ハンドルを破棄します。</summary>
    public void Dispose()
    {
        entered.Dispose();
        release.Dispose();
    }
}
