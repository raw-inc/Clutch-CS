using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>補助プロセスだけで、標準入出力の継承と利用者環境の読み取りを行います。</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsTerminalHandles
{
    /// <summary>サービスの検索パスではなく、起動時に取得した利用者の環境ブロックを読みます。</summary>
    /// <returns>実行先ユーザーの検索パスです。</returns>
    internal static string? SearchPath(IntPtr environment)
    {
        string key = "PATH=";
        while (Marshal.PtrToStringUni(environment) is { Length: not 0 } entry)
        {
            if (entry.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                return entry[key.Length..];
            }
            environment += (entry.Length + 1) * sizeof(char);
        }
        return null;
    }

    /// <summary>パイプ実行のときだけ STARTUPINFO の標準ハンドルを指定します。</summary>
    internal static void Redirect(IntPtr startup)
    {
        int flags = Environment.Is64BitProcess ? 60
                                               : 44;
        int handles = Environment.Is64BitProcess ? 80
                                                 : 56;
        Marshal.WriteInt32(startup, flags, 0x100);
        for (int index = 0; index < 3; index++)
        {
            IntPtr handle = GetStdHandle(-10 - index);
            if (!SetHandleInformation(handle, 1, 1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            Marshal.WriteIntPtr(startup, handles + index * IntPtr.Size, handle);
        }
    }

    /// <summary>標準ハンドルを取得します。</summary>
    /// <returns>借用するハンドルです。</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetStdHandle(int which);

    /// <summary>子プロセスへ渡す標準ハンドルに継承フラグを設定します。</summary>
    /// <returns>変更の成否です。</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
