using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ReArtWord.Contents.BackgroundService.CoreService.Desktop.Capture;

/// <summary>画面ごとに FFmpeg の取得を単調時計の周期に合わせます。</summary>
internal sealed partial class DesktopCaptureClock : IDisposable
{
    // 一回分をパイプの容量より大きくし、画面の更新待ちや符号化の遅れで合図がたまらないようにします。
    private static readonly (int Width, int Height) size = (64, 32);
    private static readonly byte[] pulse = new byte[size.Width * size.Height * 4];
    private readonly string name = "contents-desktop-clock-" + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServerStream pipe;
    private int framesPerSecond;

    /// <summary>映像や入力とは別に、この取得プロセスだけが読むパイプを作成します。</summary>
    internal DesktopCaptureClock()
    {
        pipe = new(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 0, pulse.Length / 2);
    }

    /// <summary>取得前に合図を一つ読み、画面の変更があったときだけ実画像を渡します。</summary>
    /// <returns>取得の合図と DDA の出力を一対一で対応付ける入力グラフです。</returns>
    internal string Pace(string source, int fps)
    {
        framesPerSecond = fps;

        // 25 Hz と 40000 µs はグラフ内部の連番の単位です。送信時刻には使わず、
        // グラフを出た時点で -use_wallclock_as_timestamps により音声と同じ時間軸に戻します。
        string ticks = FormattableString.Invariant($"movie=//./pipe/{name}:f=rawvideo:format_opts='video_size={size.Width}x{size.Height}\\:pixel_format=bgra\\:framerate=25'");
        return $"{ticks}[tick];{source},settb=AVTB,setpts=N*40000[screen];[tick][screen]streamselect=inputs=2:map=1";
    }

    /// <summary>接続元を検証し、取得停止まで専用スレッドで合図を送ります。</summary>
    /// <returns>タイマーと送信処理の終了です。</returns>
    internal async Task RunAsync(Process encoder, CancellationTokenSource? capture, CancellationToken cancellationToken = default)
    {
        // デスクトップの切替で GDI に戻った場合は、合図を待つ入力がありません。
        if (!OperatingSystem.IsWindows() || framesPerSecond == 0)
        {
            return;
        }
        try
        {
            using CancellationTokenSource opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            opening.CancelAfter(TimeSpan.FromSeconds(5));
            await pipe.WaitForConnectionAsync(opening.Token).ConfigureAwait(false);
            DesktopWorkerProcess.Verify(pipe, encoder);
            await Task.Factory.StartNew(() => Send(cancellationToken), cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // パイプ接続前でも取得の終了に従います。
        }
        finally
        {
            if (capture is not null)
            {
                await capture.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>専用パイプの接続を閉じます。</summary>
    public void Dispose() => pipe.Dispose();

    /// <summary>書き込みが次の期限に間に合わなければ、遅れた回を取り戻さずに次の周期から再開します。</summary>
    private void Send(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using FrameTimer timer = new();
        WaitHandle[] signals = [timer, cancellationToken.WaitHandle];
        double period = (double)Stopwatch.Frequency / framesPerSecond;
        double next = Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // 静止中は読み手が DDA で待つため、停止時は必ず先に FFmpeg を終了させます。
                pipe.Write(pulse);
            }
            catch (IOException) when (!pipe.IsConnected)
            {
                return;
            }
            next += period;
            long now = Stopwatch.GetTimestamp();
            if (next <= now)
            {
                next = now + period;
            }
            long due = -Math.Max(1L, (long)((next - now) * TimeSpan.TicksPerSecond / Stopwatch.Frequency));
            if (!SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            if (WaitHandle.WaitAny(signals) != 0)
            {
                return;
            }
        }
    }

    /// <summary>システム全体のタイマー分解能を変更せず、取得の期限を待ちます。</summary>
    private sealed class FrameTimer : WaitHandle
    {
        /// <summary>高分解能の待機タイマーを作成します。</summary>
        internal FrameTimer()
        {
            uint highResolution = 2;
            uint synchronizeAndModify = 0x00100002;
            SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, highResolution, synchronizeAndModify);
            if (SafeWaitHandle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    /// <summary>待機タイマーを作成します。</summary>
    /// <returns>タイマーのハンドルです。</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    /// <summary>次の一回の相対期限を指定します。</summary>
    /// <returns>期限を設定できたかです。</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr context, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
