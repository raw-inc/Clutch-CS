using System.Diagnostics;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;

/// <summary>保存済みの候補ファイルを同じ排他内で一度だけ公開します。</summary>
internal static class RepositoryFileReplacement
{
    // 保存先の Mutex を保持したままなので、導入処理の停止待ち時間は使いません。
    // 経路切替の排他と同じ 20 ms 間隔で、通常の生存通知周期（1 秒）の 1/10 までに限ります。
    private static readonly TimeSpan interval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan maximumWait = TimeSpan.FromMilliseconds(100);

    /// <summary>Windows で読み手が置換を妨げた場合に限り、フラッシュ済みの同じ候補で再試行します。</summary>
    internal static void Move(string source, string destination, CancellationToken cancellationToken)
    {
        long started = 0;
        bool checkedAfterClose = false;
        Exception? last = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(source, destination, true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException
                && (error.HResult & 0xffff) is 5 or 32 or 33 && File.Exists(source))
            {
                started = last is null ? Stopwatch.GetTimestamp()
                                       : started;
                last = error;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if ((last.HResult & 0xffff) == 5 && !Occupied(destination) && !Occupied(source))
            {
                // 読み手が File.Move の失敗直後に閉じた可能性があります。占有を確認できなければ
                // 一度だけ待たずに再確認し、ACL や書込禁止によるアクセス拒否を長引かせません。
                if (checkedAfterClose)
                {
                    break;
                }
                checkedAfterClose = true;
                continue;
            }

            // 名前付き Mutex は取得したスレッドから解放するため、待機中にスレッドを切り替えません。
            if (maximumWait - Stopwatch.GetElapsedTime(started) < interval)
            {
                break;
            }
            cancellationToken.WaitHandle.WaitOne(interval);
        }
        while (Stopwatch.GetElapsedTime(started) < maximumWait);
        cancellationToken.ThrowIfCancellationRequested();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(last);
    }

    /// <summary>置換先を開いている読み手がいても、Windows は共有違反ではなくアクセス拒否を返すことがあります。</summary>
    /// <returns>排他的な読取りで共有違反またはロック違反を確認できた場合だけ true です。</returns>
    private static bool Occupied(string path)
    {
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle probe = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (error.HResult & 0xffff) is 32 or 33;
        }
    }
}
