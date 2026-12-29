using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.ClientHost;

/// <summary>手動起動用のスクリプトに、画面を開けることを確認してから制御を返します。</summary>
internal static class ManualClientLaunch
{
    internal static string Ready => "Clutch-CS.ClientHost ready";

    /// <summary>新しい常駐プロセスの起動通知を待ち、同じ実体が指定した保存先と URL を使用中か確認します。</summary>
    /// <returns>画面を開ける場合は 0、子プロセスの起動に失敗した場合はその終了コードです。</returns>
    internal static async Task<int> StartAsync(ClientHostOptions options, ClientHostInstance instance, CancellationToken cancellationToken = default)
    {
        ProcessStartInfo start = new(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string value in new[] { "manual-host", "--state", options.StateDirectory, "--appearance", options.AppearancePath!, "--listen", options.Listen.AbsoluteUri })
        {
            start.ArgumentList.Add(value);
        }
        using Process child = Process.Start(start) ?? throw new IOException("ClientHost を起動できません。");
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InstallationDefaults.ReadyTimeout);
        bool ready = false;
        try
        {
            string? message = await child.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (string.Equals(message, Ready, StringComparison.Ordinal))
            {
                await instance.VerifyAsync(child.Id, timeout.Token).ConfigureAwait(false);
                ready = true;
                return 0;
            }
            await ProcessCompletion.WaitAsync(child, timeout.Token).ConfigureAwait(false);
            if (child.ExitCode != 0)
            {
                string error = await child.StandardError.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await Console.Error.WriteAsync(error.AsMemory(), timeout.Token).ConfigureAwait(false);
                return child.ExitCode;
            }

            // 同時に別の起動要求が保存先を確保した場合は、その実体を改めて確認します。
            await instance.VerifyAsync(null, timeout.Token).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            // 期限切れや照合失敗で、この呼び出しが起動した子だけを回収します。
            if (!ready && !ProcessCompletion.HasExited(child))
            {
                child.Kill();
                using CancellationTokenSource stop = new(InstallationDefaults.StopTimeout);
                await ProcessCompletion.WaitAsync(child, stop.Token).ConfigureAwait(false);
            }
        }
    }
}
