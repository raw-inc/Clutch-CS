using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.CoreService.Desktop.Capture;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Management;

/// <summary>映像試験で起動した FFmpeg・FFprobe の終了を待ち、出力と診断を回収します。</summary>
internal static class DesktopMediaProcess
{
    /// <summary>試験の期限を超えた場合も、プロセスと入出力を回収してから元の例外を返します。</summary>
    /// <returns>終了コードが 0 のときの標準出力です。</returns>
    internal static async Task<string> RunAsync(ProcessStartInfo start, DesktopCaptureClock? clock = null, bool requireEmptyError = false, CancellationToken cancellationToken = default)
    {
        using Process process = new() { StartInfo = start };
        Assert.True(process.Start());
        return await CollectAsync(process, clock, requireEmptyError, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>終了待ちと並行して出力を読み取り、画面取得の合図を送る場合はその終了も待ちます。</summary>
    /// <returns>試験で検査するフレーム情報や映像のメタデータです。</returns>
    private static async Task<string> CollectAsync(Process process, DesktopCaptureClock? clock, bool requireEmptyError, CancellationToken cancellationToken)
    {
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        Task ticks = clock?.RunAsync(process, null, cancellationToken) ?? Task.CompletedTask;
        Task streams = Task.WhenAll(output, error, ticks);
        try
        {
            await ProcessCompletion.WaitAsync(process, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!ProcessCompletion.HasExited(process))
            {
                process.Kill(entireProcessTree: true);
            }
            await ProcessCompletion.WaitAsync(process, CancellationToken.None).ConfigureAwait(false);

            // 終了待ちと読み取りは同じ期限で取り消されます。後片付けで発生した読み取りの
            // キャンセルによって、終了待ちが失敗した理由を上書きしないようにします。
            await streams.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await ticks.ConfigureAwait(false);
        string diagnostic = await error.ConfigureAwait(false);
        Assert.True(process.ExitCode == 0, diagnostic);
        if (requireEmptyError)
        {
            Assert.Empty(diagnostic);
        }
        return await output.ConfigureAwait(false);
    }
}
