using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Buffers.Binary;
using System.Runtime.Versioning;
using Porta.Pty;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.CoreService.Windows;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>直接起動と Windows のトークン切替で引数境界と実アプリの起動確認を共有します。</summary>
internal static class TerminalLauncher
{
    /// <summary>標準ストリームを分離したまま、確認済みの権限で起動します。</summary>
    /// <returns>呼出側で出力を読み、終了を待つプロセスです。</returns>
    internal static async Task<Process> StartAsync(TerminalLaunch launch, CancellationToken cancellationToken = default)
    {
        TerminalApplication app = launch.Application;
        if (OperatingSystem.IsWindows() && WindowsInteractiveIdentity.IsAdministrator())
        {
            using NamedPipeServerStream pipe = ReadyPipe(out string name);
            PtyOptions options = Helper(launch, name);
            using ProcessStartInfoScope holder = new(Start(options.App, options.CommandLine, options.Cwd));
            await ConfirmAsync(pipe, holder.Process.Id, app, cancellationToken).ConfigureAwait(false);
            return holder.Take();
        }
        (string file, string directory) = TerminalPaths.Resolve(app, TerminalPaths.Home(), Environment.GetEnvironmentVariable("PATH"));
        return Start(file, app.Arguments, directory);
    }

    /// <summary>実行ファイルと引数を一つずつ OS の起動 API に渡します。</summary>
    /// <returns>起動したプロセスです。</returns>
    private static Process Start(string executable, IReadOnlyList<string> arguments, string directory)
    {
        ProcessStartInfo start = new(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        return Process.Start(start) ?? throw new InvalidOperationException("Application did not start.");
    }

    /// <summary>対話用アプリでも既存のシェル候補を変更せず、指定したアプリだけを起動します。</summary>
    /// <returns>セッションが所有する疑似端末です。</returns>
    internal static async Task<IPtyConnection> StartPtyAsync(TerminalLaunch launch, CancellationToken cancellationToken = default)
    {
        TerminalApplication app = launch.Application;
        if (OperatingSystem.IsWindows() && WindowsInteractiveIdentity.IsAdministrator())
        {
            using NamedPipeServerStream pipe = ReadyPipe(out string name);
            using ProcessStartInfoScope holder = new(await PtyProvider.SpawnAsync(Helper(launch, name), cancellationToken).ConfigureAwait(false));
            await ConfirmAsync(pipe, holder.Pty.Pid, app, cancellationToken).ConfigureAwait(false);
            return holder.TakePty();
        }
        (string file, string directory) = TerminalPaths.Resolve(app, TerminalPaths.Home(), Environment.GetEnvironmentVariable("PATH"));
        PtyOptions options = new() { UseAsyncIo = OperatingSystem.IsWindows(), App = file, CommandLine = app.Arguments.ToArray(), Cwd = directory, Name = "xterm-256color", Cols = 100, Rows = 30 };
        if (OperatingSystem.IsWindows())
        {
            // Porta.Pty 2.2.2 の自動引用では空引数が消え、空白を含む引数の末尾にある
            // バックスラッシュも減りました。権限切替時と同じ Windows の引用規則を一度だけ適用します。
            options.VerbatimCommandLine = true;
            options.CommandLine = app.Arguments.Select(WindowsProcessLaunch.Quote).ToArray();
        }
        return await PtyProvider.SpawnAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>補助プロセスの引数には利用者の操作内容を載せません。</summary>
    /// <returns>同一アカウントの起動確認用パイプです。</returns>
    private static NamedPipeServerStream ReadyPipe(out string name)
    {
        name = "contents-terminal-app-" + Guid.NewGuid().ToString("N");
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
    }

    /// <summary>計画で確認したアカウントと現在のトークンを突き合わせます。</summary>
    /// <returns>引数を受け取る補助プロセスの設定です。</returns>
    [SupportedOSPlatform("windows")]
    private static PtyOptions Helper(TerminalLaunch launch, string name)
    {
        TerminalPrincipal principal = launch.Principal;
        PtyOptions options = new() { UseAsyncIo = true, App = principal.Identity, Cwd = AppContext.BaseDirectory, Name = "xterm-256color", Cols = 100, Rows = 30 };
        bool elevated = principal.Privilege is not "user";
        TerminalIdentity.Configure(options, elevated, name, principal.Strict, principal.Identity);
        options.CommandLine = [.. options.CommandLine, "application"];
        return options;
    }

    /// <summary>起動した補助プロセスにだけ引数を渡し、対象アプリの作成を待ちます。</summary>
    /// <returns>実アプリの起動確認です。</returns>
    [SupportedOSPlatform("windows")]
    private static async Task ConfirmAsync(NamedPipeServerStream pipe, int pid, TerminalApplication app, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false);
        if (!WindowsProcessNative.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint actual) || actual != pid)
        {
            throw new UnauthorizedAccessException();
        }
        await TerminalPackets.WriteAsync(pipe, app, TerminalPackets.RequestLimit, limit.Token).ConfigureAwait(false);
        byte[] response = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(response, limit.Token).ConfigureAwait(false);
        int started = BinaryPrimitives.ReadInt32LittleEndian(response);
        if (started <= 0)
        {
            throw new Win32Exception(-started);
        }
    }
}
