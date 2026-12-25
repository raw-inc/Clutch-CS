using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using Porta.Pty;
using ReArtWord.Contents.BackgroundService.CoreService.Windows;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>PTY補助プロセスの起動と、ユーザーシェルの実際の作成成功を区別します。</summary>
internal static class TerminalStartup
{
    /// <summary>対話シェルの初期表示と作業フォルダーを指定します。</summary>
    /// <returns>疑似端末の起動設定です。</returns>
    internal static PtyOptions ShellOptions(string shell)
    {
        // Porta.Pty 2.2.2 の Windows 版は非同期 I/O の場合だけ、プロセス終了時に
        // 疑似コンソールを閉じます。同期 I/O では最終出力の後も EOF を受け取れず、
        // アプリが終了しても共有端末が実行中のまま残ることを実機で確認しました。
        // https://github.com/tomlm/Porta.Pty/tree/016b6ea14d18aa1f44537aaf78e7c145dae88c76
        return new()
        {
            App = shell,
            UseAsyncIo = OperatingSystem.IsWindows(),
            Cwd = Execution.TerminalPaths.Home(),
            Cols = 100,
            Rows = 30,
            Name = "xterm-256color",
            CommandLine = [],
        };
    }

    /// <summary>権限切替が必要なWindowsでは認証した補助プロセスの作成結果を待ちます。</summary>
    /// <returns>起動確認済みのPTYです。失敗した一回は回収します。</returns>
    // 抑制理由: 成功時だけPTYの所有権を呼出元へ移し、失敗時はfinallyで回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "成功したPTYだけを呼出元へ移し、失敗時はfinallyで破棄します。")]
    internal static async Task<(IPtyConnection Process, bool System)> SpawnAsync(PtyOptions options, bool elevated, bool strictUserToken, string expectedSid, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || !WindowsInteractiveIdentity.IsAdministrator())
        {
            TerminalIdentity.Configure(options, elevated);
            return (await PtyProvider.SpawnAsync(options, cancellationToken).ConfigureAwait(false), false);
        }
        string name = "contents-terminal-start-" + Guid.NewGuid().ToString("N");
        using NamedPipeServerStream pipe = new(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        bool system = TerminalIdentity.Configure(options, elevated, name, strictUserToken, expectedSid);
        IPtyConnection? process = await PtyProvider.SpawnAsync(options, cancellationToken).ConfigureAwait(false);
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (!WindowsProcessNative.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != process.Pid)
            {
                throw new IOException("The terminal startup pipe belongs to another process.");
            }
            byte[] response = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            int result = BinaryPrimitives.ReadInt32LittleEndian(response);
            if (result < 0)
            {
                throw new Win32Exception(-result);
            }
            if (result == 0)
            {
                throw new InvalidOperationException("The selected user or terminal privilege became unavailable before the shell started.");
            }
            IPtyConnection started = process;
            process = null;
            return (started, system);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    process.Kill();
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }
}
