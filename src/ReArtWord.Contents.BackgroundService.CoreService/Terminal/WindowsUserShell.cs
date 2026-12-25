using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;
using ReArtWord.Contents.BackgroundService.CoreService.Windows;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>PTYに接続した補助プロセスから、指定したユーザー権限でシェルを起動します。</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsUserShell
{
    /// <summary>親PTYのコンソールを継承し、ユーザー環境で起動したシェルの終了まで待ちます。</summary>
    /// <returns>シェルの終了コードです。</returns>
    internal static async Task<int> RunAsync(string shell, bool elevated, string userSid, string readyPipe, bool strictUserToken, bool direct, CancellationToken cancellationToken = default)
    {
        PipeDirection direction = direct ? PipeDirection.InOut
                                         : PipeDirection.Out;
        using NamedPipeClientStream pipe = new(".", readyPipe, direction);
        await pipe.ConnectAsync(10000, cancellationToken).ConfigureAwait(false);
        try
        {
            TerminalApplication? app = null;
            if (direct)
            {
                app = await TerminalPackets.ReadAsync<TerminalApplication>(pipe, TerminalPackets.RequestLimit, cancellationToken).ConfigureAwait(false);
                app.Validate();
            }
            return RunUser(shell, elevated, userSid, pipe, strictUserToken, app);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            int result = 0;
            if (exception is Win32Exception native)
            {
                result = -native.NativeErrorCode;
            }
            Report(pipe, result);
            return 1;
        }
    }

    /// <summary>要求受付時と同じSIDを確認し、ユーザー環境をPTYへ接続します。</summary>
    /// <returns>起動したシェルの終了コードです。</returns>
    private static int RunUser(string shell, bool elevated, string userSid, NamedPipeClientStream ready, bool strictUserToken, TerminalApplication? app)
    {
        using SafeAccessTokenHandle token = WindowsInteractiveIdentity.UserToken(elevated, strictUserToken);
        using WindowsIdentity user = new(token.DangerousGetHandle());
        if (!string.Equals(user.User?.Value, userSid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The interactive user changed before the terminal started.");
        }

        // エイリアスはユーザーごとに変わります。Core での選択後にログオン状態や
        // 登録が変わっていないか、実際に起動に使うトークンでも確認します。
        if (app is null && TerminalShell.IsUserAlias(shell)
            && (elevated || !string.Equals(WindowsPowerShellAlias.Read(user, userSid), shell, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("The PowerShell alias is no longer available for this user.");
        }
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem)
        {
            // コンソールを共有するため、利用者トークンをPTY補助プロセスのセッションへ置きます。
            using Process current = Process.GetCurrentProcess();
            int session = current.SessionId;
            if (!WindowsProcessNative.SetTokenInformation(token, 12, ref session, sizeof(int)))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        if (!WindowsProcessNative.CreateEnvironmentBlock(out IntPtr environment, token, false))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            char[] profile = new char[32768];
            int length = profile.Length;
            if (!WindowsProcessNative.GetUserProfileDirectoryUnsafe(token, profile, ref length))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            string directory = new(profile, 0, length - 1);
            if (app is not null)
            {
                (shell, directory) = TerminalPaths.Resolve(app, directory, WindowsTerminalHandles.SearchPath(environment));
            }
            return Start(token, shell, directory, environment, ready, identity.IsSystem, app);
        }
        finally
        {
            _ = WindowsProcessNative.DestroyEnvironmentBlock(environment);
        }
    }

    /// <summary>Win32 STARTUPINFOをゼロ初期化し、既存のコンソールとジョブを継承します。</summary>
    /// <returns>待機したプロセスの終了コードです。</returns>
    private static int Start(SafeAccessTokenHandle token, string shell, string directory, IntPtr environment,
        NamedPipeClientStream ready, bool serviceDesktop, TerminalApplication? app){
        int size = 68;
        if (Environment.Is64BitProcess)
        {
            size = 104;
        }
        IntPtr startup = Marshal.AllocHGlobal(size + sizeof(char));
        IntPtr command = IntPtr.Zero;
        try
        {
            Marshal.Copy(new byte[size + sizeof(char)], 0, startup, size + sizeof(char));
            Marshal.WriteInt32(startup, size);

            if (serviceDesktop)
            {
                // SYSTEMでは利用者専用の非対話デスクトップを選び、サービスのDACLを変更しません。
                Marshal.WriteIntPtr(startup, 2 * IntPtr.Size, startup + size);
            }
            bool redirect = app is { Pty: false };
            if (app is not null)
            {
                if (redirect)
                {
                    WindowsTerminalHandles.Redirect(startup);
                }
                string arguments = string.Join(' ', new[] { shell }.Concat(app.Arguments).Select(WindowsProcessLaunch.Quote));
                command = Marshal.StringToHGlobalUni(arguments);
            }
            if (!WindowsProcessNative.CreateProcessAsUserW(token, shell, command, IntPtr.Zero, IntPtr.Zero, redirect, 0x400, environment, directory, startup, out WindowsProcessInformation process))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            try
            {
                Report(ready, checked((int)process.ProcessId));
                if (WindowsProcessNative.WaitForSingleObject(process.Process, uint.MaxValue) != 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                if (!WindowsProcessNative.GetExitCodeProcess(process.Process, out int code))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                return code;
            }
            finally
            {
                _ = WindowsProcessNative.CloseHandle(process.Thread);
                _ = WindowsProcessNative.CloseHandle(process.Process);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(command);
            Marshal.FreeHGlobal(startup);
        }
    }

    /// <summary>シェル作成の成否をコンソール出力と混ぜずに通知します。</summary>
    private static void Report(NamedPipeClientStream pipe, int result)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, result);
        pipe.Write(bytes);
        pipe.Flush();
    }
}
