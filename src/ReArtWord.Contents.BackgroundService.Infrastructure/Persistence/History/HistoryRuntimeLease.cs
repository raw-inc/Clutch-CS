using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>同じ保存先を使う CoreService の二重起動と、稼働中のオフライン保守を防ぎます。</summary>
public static class HistoryRuntimeLease
{
    /// <summary>旧 Core の終了を待ち、保存先を開く前にこの Core が専有します。</summary>
    /// <returns>通信、ログ、データベースを解放するまで保持するハンドルです。待機期限に達した場合は null を返します。</returns>
    public static async Task<FileStream?> TryAcquireCoreAsync(string directory, CancellationToken cancellationToken = default)
    {
        // SCM の停止待ちには上限があり、旧プロセスの終了より前に次の起動が始まる場合があります。
        // 旧版が共有で開くのと同じファイルを専有すれば、旧版からの切替時にも両方が起動しません。
        Stopwatch elapsed = Stopwatch.StartNew();
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return Open(directory, FileShare.None);
            }
            catch (IOException error) when (SharingViolation(error))
            {
                TimeSpan remaining = InstallationDefaults.StopTimeout - elapsed.Elapsed;
                if (TimeSpan.Zero < remaining)
                {
                    await Task.Delay(TimeSpan.FromTicks(Math.Min(remaining.Ticks, InstallationDefaults.PollInterval.Ticks)), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        while (elapsed.Elapsed < InstallationDefaults.StopTimeout);
        return null;
    }

    /// <summary>共有違反だけを待機対象とし、保存先やアクセス権の異常は直ちに通知します。</summary>
    /// <returns>Windows の共有違反・ロック違反、または Unix の EWOULDBLOCK なら true です。</returns>
    private static bool SharingViolation(IOException error)
    {
        if (OperatingSystem.IsWindows())
        {
            return (error.HResult & 0xffff) is 32 or 33;
        }
        return error.HResult is 11 or 35;
    }

    /// <summary>旧版と同じ共有モードで保存先を使用し、停止中専用の履歴保守を拒否します。</summary>
    /// <returns>Core終了まで呼出元が保持する利用記録です。</returns>
    public static FileStream Acquire(string directory) => Open(directory, FileShare.ReadWrite);

    /// <summary>明示した停止中保守だけが、保存先を開く前に専有します。</summary>
    /// <returns>保守の全寿命で保持する専有記録です。</returns>
    public static FileStream AcquireOffline(string directory) => Open(directory, FileShare.None);

    /// <summary>解決済みの保存先だけへ同じ固定名を使用します。</summary>
    /// <returns>所有元が破棄するhandleです。</returns>
    private static FileStream Open(string directory, FileShare sharing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("保存先は絶対パスで指定してください。", nameof(directory));
        }
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, "history-runtime.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, sharing);
    }
}
