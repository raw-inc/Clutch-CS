using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

/// <summary>入替対象の配置から起動したプロセスの終了を確認します。</summary>
internal static class InstallationProcesses
{
    /// <summary>Linux では大文字と小文字の異なる実行ファイルを区別します。</summary>
    internal static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal
                                                                                 : StringComparison.OrdinalIgnoreCase;

    /// <summary>サービスの停止応答だけで入替を始めず、停止前から保持した実体の終了を待ちます。</summary>
    /// <returns>この配置を使うプロセスの終了確認です。別途起動したプロセスには停止を要求しません。</returns>
    internal static async Task WaitForServiceExitAsync(string executable, Func<CancellationToken, Task> stopService, CancellationToken cancellationToken = default)
    {
        Process[] candidates = Candidates(executable);
        try
        {
            List<Process> matched = [];
            foreach (Process process in candidates)
            {
                if (TryHold(process, executable))
                {
                    matched.Add(process);
                }
            }
            await stopService(cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(InstallationDefaults.StopTimeout);
            foreach (Process process in matched)
            {
                await ProcessCompletion.WaitAsync(process, timeout.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (Process process in candidates)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>停止中に別の実体が起動した場合も、同じ配置を使用中なら入替や削除を中止します。</summary>
    /// <returns>同名プロセスのうち実行パスも一致するものがあるかどうかです。</returns>
    internal static bool InUse(string executable)
    {
        executable = Path.GetFullPath(executable);
        Process[] processes = Candidates(executable);
        try
        {
            return processes.Any(process => Matches(process, executable));
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Unix では Clutch-CS.CoreService などの末尾もプロセス名に含まれます。</summary>
    /// <returns>実行パスの照合前の候補です。呼び出し元がすべて解放します。</returns>
    internal static Process[] Candidates(string executable)
    {
        string name = Path.GetFileName(executable);
        if (OperatingSystem.IsWindows())
        {
            name = Path.GetFileNameWithoutExtension(name);
        }
        return Process.GetProcessesByName(name);
    }

    /// <summary>停止要求の前にハンドルを確保し、その間に PID が再利用されていないか再度照合します。</summary>
    /// <returns>確保したプロセスが同じ配置を使っているかどうかです。</returns>
    internal static bool TryHold(Process process, string executable)
    {
        if (!Matches(process, executable))
        {
            return false;
        }
        _ = process.SafeHandle;
        return Matches(process, executable);
    }

    /// <summary>インストール先と同じ実行ファイルを使っているかを確認します。</summary>
    /// <returns>実行パスの一致です。</returns>
    private static bool Matches(Process process, string executable)
    {
        StringComparison comparison = StringComparison.Ordinal;
        if (OperatingSystem.IsWindows())
        {
            comparison = StringComparison.OrdinalIgnoreCase;
        }
        return string.Equals(ProcessExecutable.GetPath(process), executable, comparison);
    }

    /// <summary>別配置や同名の別実行物を停止せず、対象PIDの終了を確認します。</summary>
    /// <returns>対象clientの停止完了です。</returns>
    internal static async Task StopClientAsync(InstallationRecord record, CancellationToken cancellationToken = default)
    {
        string clientRecord = Path.Combine(record.Settings.Root, "client", WebClientCatalog.RecordName);
        if (record.Settings.WebClient is not null || File.Exists(clientRecord))
        {
            return;
        }
        string executable = Path.Combine(record.Settings.Root, "client", record.ClientEntryPoint);
        await StopExecutableAsync(executable, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>確認済み実行パスのプロセスだけを停止します。</summary>
    /// <returns>全対象の停止確認です。</returns>
    internal static Task StopExecutableAsync(string executable, CancellationToken cancellationToken = default)
        => StopExecutableAsync(executable, null, cancellationToken);

    /// <summary>サービス停止要求の前に対象を確保し、列挙から消えた実体も終了まで待ちます。</summary>
    /// <returns>対象プロセスの終了確認です。</returns>
    // 抑制理由: 列挙した全ハンドルは、停止待機の成功・失敗によらずfinallyで回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "停止要求前に確保したハンドルをfinallyまで保持します。")]
    internal static async Task StopExecutableAsync(string executable, Func<CancellationToken, Task>? requestStop, CancellationToken cancellationToken = default)
    {
        Process[] processes = Candidates(executable);
        List<(Process Handle, ProcessIdentity Identity)> targets = [];
        try
        {
            foreach (Process process in processes)
            {
                if (!TryHold(process, executable))
                {
                    continue;
                }
                targets.Add((process, ProcessOs.Identity(process)));
            }
            if (requestStop is not null)
            {
                await requestStop(cancellationToken).ConfigureAwait(false);
            }
            foreach ((Process process, ProcessIdentity identity) in targets)
            {
                EOutcome stopped = await ProcessOs.StopAsync(process, identity, EProcessStopPolicy.Force, (int)InstallationDefaults.StopTimeout.TotalMilliseconds,
                    new DefaultProcessPlatform(), cancellationToken).ConfigureAwait(false);
                if (stopped != EOutcome.Succeeded)
                {
                    throw new IOException("The client process could not be stopped. Its files were retained.");
                }
            }
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
        if (requestStop is not null)
        {
            // サービス停止中に起動した同じ配置の実体も、従来どおり停止対象に含めます。
            await StopExecutableAsync(executable, cancellationToken).ConfigureAwait(false);
        }
    }
}
