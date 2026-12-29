using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>試験で起動・観測した実体のハンドルを、回収完了まで保持します。</summary>
internal sealed class TestProcessHandles : IDisposable
{
    private readonly Dictionary<ProcessIdentity, Process> handles = [];

    /// <summary>現在保持している実体です。</summary>
    internal IReadOnlyCollection<ProcessIdentity> Identities => handles.Keys;

    /// <summary>開始時刻まで照合できた実体だけを保持します。</summary>
    // 抑制理由: 照合成功時にハンドルを所有辞書へ移譲し、それ以外はfinallyで回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "確保したハンドルはStopまたはDisposeで回収します。"),
     SuppressMessage("SourceQuality", "RAW140", Justification = "未移譲のハンドルをfinallyで回収します。")]
    internal void Capture(ProcessIdentity identity)
    {
        if (handles.ContainsKey(identity))
        {
            return;
        }
        Process? process = null;
        try
        {
            process = Process.GetProcessById(identity.ProcessId);
            _ = process.SafeHandle;
            if (ProcessIdentityReader.Capture(process) == identity)
            {
                handles.Add(identity, process);
                process = null;
            }
        }
        catch (InvalidOperationException error) when (MissingLinuxRecord(error) || process?.HasExited == true)
        {
            // ハンドル確保後、カーネルの起動情報を読み終える前に終了した場合です。
        }
        catch (ArgumentException)
        {
            // 初回観測より前に消えた実体は取得できません。既に保持している実体は再検索しません。
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>試験自身が起動したハンドルの所有権を引き取ります。</summary>
    /// <returns>確保した実体の識別子です。</returns>
    // 抑制理由: 新規ハンドルだけを辞書へ移し、重複や移譲失敗時は受け取ったハンドルを回収します。
    [SuppressMessage("SourceQuality", "RAW140", Justification = "所有権移譲に失敗したハンドルをfinallyで回収します。")]
    internal ProcessIdentity Own(Process process)
    {
        bool added = false;
        try
        {
            _ = process.SafeHandle;
            ProcessIdentity identity = ProcessIdentityReader.Capture(process);
            added = handles.TryAdd(identity, process);
            return identity;
        }
        finally
        {
            if (!added)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>一件の回収失敗でも残りを回収し、終了確認後にだけハンドルを解放します。</summary>
    internal void Stop(int gracefulMilliseconds = 0, int forcedMilliseconds = Timeout.Infinite)
    {
        List<Exception> failures = [];
        foreach ((ProcessIdentity identity, Process process) in handles)
        {
            try
            {
                if (!process.WaitForExit(gracefulMilliseconds))
                {
                    if (!process.HasExited)
                    {
                        try
                        {
                            if (ProcessIdentityReader.Capture(process) != identity)
                            {
                                throw new InvalidOperationException("試験が所有するプロセスの起動情報が一致しません。");
                            }
                            process.Kill(true);
                        }
                        catch (InvalidOperationException error) when (MissingLinuxRecord(error))
                        {
                            // /proc が先に消えた場合はシグナルを送らず、確保済みのハンドルで終了を待ちます。
                        }
                        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception && process.HasExited)
                        {
                            // 自然終了と重なった場合も、同じハンドルの終了シグナルまで待ちます。
                        }
                    }
                    if (!process.WaitForExit(forcedMilliseconds))
                    {
                        throw new TimeoutException($"Fixture process exit is unconfirmed: PID={identity.ProcessId}, startedAt={identity.StartedAt:O}");
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add(exception);
            }
            finally
            {
                process.Dispose();
            }
        }
        handles.Clear();
        if (failures.Count != 0)
        {
            throw new AggregateException("Some fixture processes could not be stopped; retain their files.", failures);
        }
    }

    /// <summary>起動回の読取りと同時にカーネルの記録が消えた場合だけを区別します。</summary>
    /// <returns>アクセス拒否や解析失敗の場合は false です。</returns>
    private static bool MissingLinuxRecord(InvalidOperationException error)
        => OperatingSystem.IsLinux() && error.InnerException is FileNotFoundException or DirectoryNotFoundException;

    /// <summary>停止済みの実体もOSの終了を確認してから回収します。</summary>
    public void Dispose() => Stop();
}
