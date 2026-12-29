using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

/// <summary>明示したPIDと起動時刻を照合してOS プロセスを操作します。</summary>
internal static partial class ProcessOs
{
    /// <summary>現在の実プロセスをPIDと起動時刻で識別します。</summary>
    /// <returns>操作履歴書込元の実体です。</returns>
    internal static ProcessIdentity CurrentIdentity()
    {
        using Process process = Process.GetCurrentProcess();
        return Identity(process);
    }

    /// <summary>登録済みの引数をshellを通さず起動します。</summary>
    /// <returns>実際に起動したプロセスの識別子です。</returns>
    internal static ProcessIdentity Start(ProcessDefinition definition)
    {
        using Process process = StartTracked(definition);
        return Identity(process);
    }

    /// <summary>終了コードを継続観測する所有元へ起動ハンドルを渡します。</summary>
    /// <returns>呼出元が所有して解放する実プロセスのハンドルです。</returns>
    // 抑制理由: 起動失敗時だけハンドルを回収し、元の例外と副作用の未確認状態を維持します。
    [SuppressMessage("SourceQuality", "RAW330", Justification = "起動失敗時の資源回収後も、元の起動エラーを保存境界へ伝えます。")]
    internal static Process StartTracked(ProcessDefinition definition)
    {
        if (!Path.IsPathFullyQualified(definition.ExecutablePath) || !File.Exists(definition.ExecutablePath) || !Path.IsPathFullyQualified(definition.WorkingDirectory) || !Directory.Exists(definition.WorkingDirectory))
        {
            throw new FileNotFoundException("登録済み実行物または作業ディレクトリがありません。");
        }
        ProcessStartInfo start = new(definition.ExecutablePath)
        {
            UseShellExecute = false,

            // LEGACY-FORMAT: application-launch-unspecified — 未指定の旧登録は従来のコンソール非表示を維持します。
            CreateNoWindow = definition.Launch?.Window != EProcessWindowMode.Default,
            WindowStyle = definition.Launch?.Window switch { EProcessWindowMode.NoWindow => ProcessWindowStyle.Hidden, _ => ProcessWindowStyle.Normal },
            WorkingDirectory = definition.WorkingDirectory,
        };

        foreach (string argument in definition.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        Process process = new() { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                throw new IOException("登録processを起動できませんでした。");
            }
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    /// <summary>PID再利用を区別して実生存を確認します。</summary>
    /// <returns>生存、終了、または取得不能のnullです。</returns>
    internal static bool? IsRunning(ProcessIdentity? identity)
    {
        if (identity is null)
        {
            return false;
        }
        try
        {
            using Process process = Process.GetProcessById(identity.ProcessId);
            if (ProcessCompletion.HasExited(process))
            {
                return false;
            }
            if (OperatingSystem.IsLinux() && identity.LinuxStart is null)
            {
                return null;
            }
            return Identity(process) == identity;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>照合失敗を終了とみなさず、対象 PID の消失を独立して確認します。</summary>
    /// <returns>旧記録や同じ PID の後続がある場合は false です。</returns>
    internal static bool ConfirmedGone(ProcessIdentity identity)
    {
        if (identity.LinuxStart is null || identity.LinuxStart.BootId != ProcessIdentityReader.LinuxBootId || identity.ProcessId <= 0)
        {
            return false;
        }
        try
        {
            using Process process = Process.GetProcessById(identity.ProcessId);
            return ProcessCompletion.HasExited(process);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>停止要求より前に実体を照合し、終了確認まで保持するハンドルを確保します。</summary>
    /// <returns>呼出元が破棄するハンドルです。既に存在しない実体や再利用されたPIDはnullです。</returns>
    // 抑制理由: 照合したハンドルの所有権を呼出元へ渡し、未移譲分だけをfinallyで回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "停止要求から終了確認まで呼出元がハンドルを保持します。"),
     SuppressMessage("SourceQuality", "RAW140", Justification = "照合失敗や例外時のハンドルはfinallyで回収します。")]
    internal static Process? Open(ProcessIdentity? identity)
    {
        if (identity is null)
        {
            return null;
        }
        Process? process = null;
        try
        {
            process = Process.GetProcessById(identity.ProcessId);

            // GetProcessByIdはPIDの存在を確認するだけで、OSハンドルを保持しません。
            // Windows/.NET 10.0.13では、終了処理中にPIDの列挙から消えてもファイルが解放されていない境界を再現しました。
            // 停止後の再検索やIsRunning=falseを、資源解放の確認には使えません。
            // https://github.com/dotnet/runtime/blob/v10.0.13/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs
            // ハンドル確保後に開始時刻を照合し、停止要求とProcessCompletionの待機で同じ実体を使います。
            // PID検索だけでOSの完全終了を確認できる保証がない限り、この保持は必要です。
            _ = process.SafeHandle;
            if (Identity(process) != identity)
            {
                return null;
            }
            Process captured = process;
            process = null;
            return captured;
        }
        catch (ArgumentException)
        {
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>通常終了後の明示方針を適用し対象プロセス自身の終了を確認します。</summary>
    /// <returns>終了、手動対応待ち、または停止結果不明です。</returns>
    internal static Task<EOutcome> StopAsync(ProcessIdentity identity, EProcessStopPolicy policy, int timeoutMilliseconds, CancellationToken cancellationToken = default)
        => StopAsync(identity, policy, timeoutMilliseconds, new DefaultProcessPlatform(), cancellationToken);

    /// <summary>アプリケーションのOS境界で通常終了を要求し、その後の実終了を確認します。</summary>
    /// <returns>指定した停止方針での確認結果です。</returns>
    internal static async Task<EOutcome> StopAsync(ProcessIdentity identity, EProcessStopPolicy policy, int timeoutMilliseconds, IProcessPlatform platform, CancellationToken cancellationToken = default)
    {
        try
        {
            using Process? process = Open(identity);
            if (process is null)
            {
                if (OperatingSystem.IsLinux() && !ConfirmedGone(identity))
                {
                    return EOutcome.Unknown;
                }
                return EOutcome.Succeeded;
            }
            return await StopAsync(process, identity, policy, timeoutMilliseconds, platform, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return EOutcome.Unknown;
        }
    }

    /// <summary>所有元が確保したハンドルを使い、PIDを検索し直さずに停止を確認します。</summary>
    /// <returns>終了、手動対応待ち、または停止結果不明です。ハンドルの所有権は移しません。</returns>
    internal static async Task<EOutcome> StopAsync(Process process, ProcessIdentity identity, EProcessStopPolicy policy, int timeoutMilliseconds, IProcessPlatform platform, CancellationToken cancellationToken = default)
    {
        try
        {
            _ = process.SafeHandle;
            if (OperatingSystem.IsLinux() && ProcessCompletion.HasExited(process))
            {
                return EOutcome.Succeeded;
            }
            using SafeFileHandle? target = LinuxTarget(process.Id);
            if (target is { IsInvalid: true })
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }
            if (Identity(process) != identity)
            {
                return EOutcome.Unknown;
            }
            if (ProcessCompletion.HasExited(process))
            {
                return EOutcome.Succeeded;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.HasExited)
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        _ = await platform.CloseWindowAsync(identity, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        if (target is null && !OperatingSystem.IsMacOS())
                        {
                            return EOutcome.NotExecuted;
                        }
                        int sent = target is null ? SendSignal(identity.ProcessId, 15)
                                                  : SignalTarget(target, 15, IntPtr.Zero, 0);
                        if (target is not null && sent != 0)
                        {
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                        }
                        if (sent != 0 && !process.HasExited)
                        {
                            return EOutcome.Unknown;
                        }
                    }
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException && process.HasExited)
                {
                    // 通常終了要求の直前に終了が始まった場合も、保持したハンドルの終了シグナルまで待ちます。
                }
            }
            using CancellationTokenSource grace = new(TimeSpan.FromMilliseconds(timeoutMilliseconds));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(grace.Token, cancellationToken);
            bool timedOut = false;
            try
            {
                await ProcessCompletion.WaitAsync(process, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
            }
            if (ProcessCompletion.HasExited(process))
            {
                return EOutcome.Succeeded;
            }
            if (!timedOut)
            {
                return EOutcome.Unknown;
            }
            if (policy == EProcessStopPolicy.WaitForManual)
            {
                return EOutcome.Failed;
            }
            if (Identity(process) != identity)
            {
                return EOutcome.Unknown;
            }
            if (target is null)
            {
                process.Kill(false);
            }
            else if (SignalTarget(target, 9, IntPtr.Zero, 0) != 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }
            using CancellationTokenSource forced = new(TimeSpan.FromSeconds(10));
            await ProcessCompletion.WaitAsync(process, forced.Token).ConfigureAwait(false);
            return EOutcome.Succeeded;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or OperationCanceledException or NotSupportedException or EntryPointNotFoundException)
        {
            try
            {
                // /proc の消失と .NET の終了通知の間では、PID を開き直さず取得済みのハンドルだけを待ちます。
                if (OperatingSystem.IsLinux() && identity.LinuxStart is not null && process.Id == identity.ProcessId
                    && Disappeared(exception))
                {
                    using CancellationTokenSource exit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    exit.CancelAfter(timeoutMilliseconds);
                    await ProcessCompletion.WaitAsync(process, exit.Token).ConfigureAwait(false);
                }
                if (ProcessCompletion.HasExited(process))
                {
                    return EOutcome.Succeeded;
                }
            }
            catch (Exception unavailable) when (unavailable is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or OperationCanceledException)
            {
                // ハンドルの照会自体に失敗した場合、PID不在を根拠に成功へ変更しません。
            }
            return EOutcome.Unknown;
        }
    }

    /// <summary>OSが公開する起動時刻とPIDを一つの識別子にします。</summary>
    /// <returns>別のプロセスに再利用されるPIDだけでは一致しない識別子です。</returns>
    // PID が再利用された別のプロセスと区別するため、開始時刻を UTC に揃えます。
    internal static ProcessIdentity Identity(Process process)
    {
        return ProcessIdentityReader.Capture(process);
    }

    /// <summary>Linux の ESRCH と起動情報の消失だけを、終了待ちへ進めます。</summary>
    /// <returns>権限不足や起動情報の不一致では false です。</returns>
    private static bool Disappeared(Exception error)
    {
        int noSuchProcess = 3;
        return error is System.ComponentModel.Win32Exception native && native.NativeErrorCode == noSuchProcess
            || error.InnerException is FileNotFoundException or DirectoryNotFoundException;
    }

    /// <summary>照合からシグナル送信までの PID 再利用を防ぎます。</summary>
    /// <returns>Linux では同じ実体を指し続ける記述子、他の OS では null です。</returns>
    private static SafeFileHandle? LinuxTarget(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            return OpenTarget(pid, 0);
        }
        return null;
    }

    /// <summary>PID に対応する Linux のプロセス記述子を取得します。</summary>
    /// <returns>所有する記述子です。失敗時は無効です。</returns>
    [LibraryImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial SafeFileHandle OpenTarget(int pid, uint flags);

    /// <summary>記述子が指す実体だけに終了を要求します。</summary>
    /// <returns>成功は0、失敗は負数です。</returns>
    [LibraryImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int SignalTarget(SafeFileHandle descriptor, int signal, IntPtr info, uint flags);

    /// <summary>照合したUnix プロセスへ通常終了のSIGTERMを通知します。</summary>
    /// <returns>成功は0、権限不足や消失は非0です。</returns>
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int SendSignal(int processId, int signal);
}
