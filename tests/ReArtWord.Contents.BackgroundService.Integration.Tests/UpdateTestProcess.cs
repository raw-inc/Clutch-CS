using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>更新で PID が変わった後も、試験用の実行パスが一致するプロセスだけを停止します。</summary>
internal static class UpdateTestProcess
{
    /// <summary>別の配置を参照できない場合と、試験用プロセスを停止できない場合を区別します。</summary>
    /// <returns>試験用プロセスの終了を確認するまでの処理です。</returns>
    internal static async Task StopAsync(string executable, bool entireProcessTree)
    {
        StringComparison comparison = StringComparison.Ordinal;
        string name = Path.GetFileName(executable);
        if (OperatingSystem.IsWindows())
        {
            comparison = StringComparison.OrdinalIgnoreCase;
            name = Path.GetFileNameWithoutExtension(executable);
        }
        foreach (Process process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (!string.Equals(ProcessExecutable.GetPath(process), executable, comparison))
                {
                    continue;
                }

                // 所有を確認した後の停止失敗は呼び出し元に伝え、稼働中の配置を削除させません。
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree);
                }
                await ProcessCompletion.WaitAsync(process).ConfigureAwait(false);
            }
        }
    }
}
