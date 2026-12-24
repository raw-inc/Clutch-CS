using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>試験用の ClientHost を指定して、ビルドした管理 CLI を別プロセスで起動します。</summary>
internal static class ManagementCliProcess
{
    /// <summary>両方の出力を並行して読み、取消時にも起動したプロセスを回収します。</summary>
    /// <returns>OS が返した終了コード、標準出力、標準エラー出力です。</returns>
    internal static async Task<(int Code, string Output, string Error)> RunAsync(string url, string[] arguments, CancellationToken cancellationToken = default)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string name = "ReArtWord.Contents.BackgroundService.CommandLine";
        if (OperatingSystem.IsWindows())
        {
            name += ".exe";
        }
        string executable = Path.GetFullPath("../../../../../src/ReArtWord.Contents.BackgroundService.CommandLine/bin/" + configuration + "/net11.0/" + name, AppContext.BaseDirectory);
        ProcessStartInfo start = new(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--url");
        start.ArgumentList.Add(url);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(start) ?? throw new IOException("CLI did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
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
            await Task.WhenAll(output, error).ConfigureAwait(false);
        }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
