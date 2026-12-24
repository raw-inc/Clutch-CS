using System.Diagnostics;
using System.Text;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>プロセスの終了と両ストリームの終端を確認し、出力を制限して返します。</summary>
internal static class TerminalProcess
{
    /// <summary>受付後は呼出元の通信寿命ではなく、指定された上限と Core の停止に従います。</summary>
    /// <returns>アプリ自身の終了コードと取得できた出力です。</returns>
    internal static async Task<TerminalCompletion> ObserveAsync(Process process, TerminalStdin? input, int? seconds, CancellationToken cancellationToken = default)
    {
        using (process)
        using (input)
        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        using (CancellationTokenSource streams = new())
        {
            long start = Stopwatch.GetTimestamp();
            if (seconds is int duration)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(duration));
            }
            Task<(string Text, bool Truncated)> output = DrainAsync(process.StandardOutput.BaseStream, streams.Token);
            Task<(string Text, bool Truncated)> error = DrainAsync(process.StandardError.BaseStream, streams.Token);
            Task<bool> write = input?.PumpAsync(process.StandardInput.BaseStream, streams.Token) ?? Task.FromResult(true);
            bool interrupted = false;
            try
            {
                if (input is null)
                {
                    process.StandardInput.Close();
                }
                try
                {
                    await ProcessCompletion.WaitAsync(process, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    interrupted = true;
                    if (!ProcessCompletion.HasExited(process))
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    // 既存の CLI の強制終了と同じく、停止を確認できない場合は結果不明にします。
                    using CancellationTokenSource grace = new(TimeSpan.FromSeconds(10));
                    await ProcessCompletion.WaitAsync(process, grace.Token).ConfigureAwait(false);
                }
                DateTimeOffset finished = DateTimeOffset.UtcNow;
                long elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                // 子孫に出力パイプが継承されていても、結果を無期限には保留しません。
                streams.CancelAfter(TimeSpan.FromSeconds(10));
                (string stdout, bool shortOut) = await output.ConfigureAwait(false);
                (string stderr, bool shortError) = await error.ConfigureAwait(false);
                await streams.CancelAsync().ConfigureAwait(false);
                bool complete = await write.ConfigureAwait(false);
                string result = process.ExitCode == 0 ? "succeeded"
                                                      : "failed";
                string? reason = null;
                if (interrupted)
                {
                    result = "cancelled";
                    reason = cancellationToken.IsCancellationRequested ? "core.stopping"
                                                                       : "process.timeout";
                }
                else if (!complete)
                {
                    result = "unknown";
                    reason = "input.unconfirmed";
                }
                return new(result, process.ExitCode, stdout, stderr, reason, elapsed, shortOut || shortError, finished);
            }
            finally
            {
                await streams.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(output, error, write).ConfigureAwait(false);
            }
        }
    }

    /// <summary>先頭 32 KiB だけを保存し、残りも読み捨てて子プロセスの書き込みを止めません。</summary>
    /// <returns>UTF-8 の出力と、出力を省略したかどうかです。</returns>
    private static async Task<(string Text, bool Truncated)> DrainAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] data = new byte[32768];
        byte[] chunk = new byte[8192];
        int length = 0;
        bool truncated = false;
        try
        {
            int count;
            while ((count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) != 0)
            {
                int copy = Math.Min(data.Length - length, count);
                chunk.AsSpan(0, copy).CopyTo(data.AsSpan(length));
                length += copy;
                truncated |= copy < count;
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            truncated = true;
        }
        return (Encoding.UTF8.GetString(data, 0, length), truncated);
    }
}
