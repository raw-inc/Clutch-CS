using System.Diagnostics;
using Porta.Pty;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>端末の入力所有者とは別に、プロセスの終了と出力の終端を追跡します。</summary>
internal sealed class TerminalPtyStatus
{
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly TaskCompletionSource<int?> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool timedOut;

    /// <summary>指定された期限で停止を要求したかどうかです。</summary>
    internal bool TimedOut => timedOut;

    /// <summary>出力をすべて読み取った後、プロセスの実際の終了を確認します。</summary>
    /// <returns>終了コード、または破棄や切断で確認できなかった場合は null。</returns>
    internal async Task<int?> CompleteAsync(IPtyConnection process, CancellationToken cancellationToken = default)
    {
        int? code = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested && !process.WaitForExit(0))
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
            if (!cancellationToken.IsCancellationRequested)
            {
                code = process.ExitCode;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or IOException)
        {
            // 停止中にハンドルが失われた場合は、成功扱いせず未確認のまま返します。
        }
        finally
        {
            exited.TrySetResult(code);
        }
        return code;
    }

    /// <summary>接続を解除しても、アプリの実行期限は起動した時点から計ります。</summary>
    /// <returns>停止要求だけで終了とはせず、確認できなければ結果不明です。</returns>
    internal async ValueTask<TerminalCompletion> ObserveAsync(IPtyConnection process, Guid id, int? seconds, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (seconds.HasValue)
        {
            TimeSpan remaining = TimeSpan.FromSeconds(seconds.Value) - Stopwatch.GetElapsedTime(started);
            limit.CancelAfter(remaining < TimeSpan.Zero ? TimeSpan.Zero
                                                        : remaining);
        }
        int? result;
        try
        {
            result = await exited.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!process.WaitForExit(0))
            {
                timedOut = true;
                process.Kill();
            }

            // パイプ実行と同じ停止確認の猶予を使います。時間切れなら監視元の結果不明を維持します。
            result = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        if (result is not int code)
        {
            return new("unknown", Reason: "process.exitUnconfirmed", SessionId: id);
        }
        string outcome = code == 0 ? "succeeded"
                                   : "failed";
        string? reason = null;
        if (timedOut)
        {
            outcome = "cancelled";
            reason = "process.timeout";
        }
        return new(outcome, code, Reason: reason, DurationMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            FinishedAt: DateTimeOffset.UtcNow, SessionId: id);
    }
}
