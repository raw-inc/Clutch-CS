using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>試験用の ClientHost を指定して、ビルドした管理 CLI を別プロセスで起動します。</summary>
internal static class ManagementCliProcess
{
    /// <summary>両方の出力を並行して読み、取消時にも起動したプロセスを回収します。</summary>
    /// <returns>OS が返した終了コード、標準出力、標準エラー出力です。</returns>
    internal static Task<(int Code, string Output, string Error)> RunAsync(string url, string[] arguments, CancellationToken cancellationToken = default)
        => RunWithInputAsync(url, arguments, null, cancellationToken);

    /// <summary>対話入力とパイプの EOF を再現するため、入力を送り終えたら標準入力だけを閉じます。</summary>
    /// <returns>標準出力、標準エラーと OS が返した終了コードです。</returns>
    internal static Task<(int Code, string Output, string Error)> RunWithInputAsync(string url, string[] arguments, string? input, CancellationToken cancellationToken = default)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string name = "ReArtWord.Contents.BackgroundService.CommandLine";
        if (OperatingSystem.IsWindows())
        {
            name += ".exe";
        }
        string executable = Path.GetFullPath("../../../../../src/ReArtWord.Contents.BackgroundService.CommandLine/bin/" + configuration + "/net11.0/" + name, AppContext.BaseDirectory);
        return RunExecutableAsync(executable, ["--url", url, .. arguments], input, cancellationToken);
    }

    /// <summary>管理 CLI と ClientHost の引数を組み替えず、同じ条件で実行します。</summary>
    /// <returns>終了コードと、分離した標準出力・標準エラーです。</returns>
    internal static async Task<(int Code, string Output, string Error)> RunExecutableAsync(string executable, string[] arguments, string? input, CancellationToken cancellationToken = default)
    {
        ProcessStartInfo start = new(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.RedirectStandardInput = input is not null;
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(start) ?? throw new IOException("CLI did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
            }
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
