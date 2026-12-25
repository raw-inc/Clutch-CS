using System.Diagnostics;
using Porta.Pty;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>起動確認が返るまでは補助プロセスを所有し、受け渡せなければ回収します。</summary>
internal sealed class ProcessStartInfoScope : IDisposable
{
    private Process? process;
    private IPtyConnection? pty;

    /// <summary>パイプによる起動を監視します。</summary>
    internal ProcessStartInfoScope(Process process) => this.process = process;

    /// <summary>疑似端末による起動を監視します。</summary>
    internal ProcessStartInfoScope(IPtyConnection pty) => this.pty = pty;

    /// <summary>確認中のプロセスです。</summary>
    internal Process Process => process!;

    /// <summary>確認中の疑似端末です。</summary>
    internal IPtyConnection Pty => pty!;

    /// <summary>確認後に所有権を移します。</summary>
    /// <returns>確認済みのプロセスです。</returns>
    internal Process Take() => Interlocked.Exchange(ref process, null)!;

    /// <summary>確認後に所有権を移します。</summary>
    /// <returns>確認済みの疑似端末です。</returns>
    internal IPtyConnection TakePty() => Interlocked.Exchange(ref pty, null)!;

    /// <summary>起動確認に失敗した補助プロセスを終了します。</summary>
    public void Dispose()
    {
        try
        {
            if (process is not null && !ProcessCompletion.HasExited(process))
            {
                process.Kill(true);
            }
            pty?.Kill();
        }
        finally
        {
            process?.Dispose();
            pty?.Dispose();
        }
    }
}
