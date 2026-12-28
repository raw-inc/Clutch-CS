using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReArtWord.Contents.BackgroundService.CoreService.Windows;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>通常ユーザーに登録された Store 版 PowerShell の起動口を、アプリを起動せずに確認します。</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsPowerShellAlias
{
    /// <summary>サービスの環境変数ではなく、端末を起動するユーザーのトークンで照会します。</summary>
    /// <returns>現在有効なエイリアス。利用者の切替中や未ログオン時は候補に加えません。</returns>
    internal static string? Find(bool strict, string? expectedSid = null)
    {
        try
        {
            if (WindowsInteractiveIdentity.IsAdministrator())
            {
                using SafeAccessTokenHandle token = WindowsInteractiveIdentity.UserToken(false, strict);
                using WindowsIdentity user = new(token.DangerousGetHandle());
                return Read(user, expectedSid);
            }
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            return Read(current, expectedSid);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
        {
            // ストアの登録を確認できなくても、通常のシェルは引き続き利用できます。
            return null;
        }
    }

    /// <summary>起動に使うトークンと照合し、別の利用者や昇格トークンには引き継ぎません。</summary>
    /// <returns>対象ユーザーの有効なパスだけを返します。</returns>
    internal static string? Read(WindowsIdentity user, string? expectedSid)
    {
        if (user.User is null || user.IsSystem || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)
            || expectedSid is not null && !string.Equals(user.User.Value, expectedSid, StringComparison.Ordinal))
        {
            return null;
        }

        // https://learn.microsoft.com/windows/win32/api/shlobj_core/nf-shlobj_core-shgetknownfolderpath
        Guid localAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        uint doNotVerify = 0x4000;
        int result = GetKnownFolderPath(in localAppData, doNotVerify, user.AccessToken, out IntPtr folder);
        try
        {
            string? root = result == 0 ? Marshal.PtrToStringUni(folder)
                                       : null;
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) || !char.IsAsciiLetter(root[0]))
            {
                return null;
            }
            string alias = Path.Combine(root, "Microsoft", "WindowsApps", "pwsh.exe");
            return WindowsIdentity.RunImpersonated(user.AccessToken, () => Registered(alias)) ? alias
                                                                                              : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(folder);
        }
    }

    /// <summary>同名の通常ファイルや他製品のエイリアスを PowerShell として提示しません。</summary>
    /// <returns>Windows が登録した PowerShell の起動リンクを確認できたかを返します。</returns>
    private static bool Registered(string alias)
    {
        // 同じ名前を複数のパッケージが宣言できます。リンク先を直接起動すると
        // パッケージの DLL を読めないため、確認にだけ使い、起動には必ず alias を渡します。
        // https://devblogs.microsoft.com/insidemsix/activation-via-command-line/
        uint openExisting = 3, openReparsePoint = 0x00200000, getReparsePoint = 0x000900a8;
        using SafeFileHandle file = CreateFile(alias, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (file.IsInvalid)
        {
            return false;
        }
        Span<byte> buffer = stackalloc byte[16384];
        return DeviceIoControl(file, getReparsePoint, IntPtr.Zero, 0, buffer, buffer.Length, out int bytes, IntPtr.Zero)
            && IsPowerShellLink(buffer[..bytes]);
    }

    /// <summary>APPEXECLINK の先頭にあるパッケージファミリとアプリ ID を検査します。</summary>
    /// <returns>別形式や途中で切れた登録は不明として除外します。</returns>
    internal static bool IsPowerShellLink(ReadOnlySpan<byte> data)
    {
        // FSCTL_GET_REPARSE_POINT の共通ヘッダー (8 bytes) と版番号 (4 bytes) に
        // UTF-16 の文字列が続きます。パッケージ更新で変わる物理パスは保持しません。
        // https://learn.microsoft.com/windows/win32/api/winioctl/ni-winioctl-fsctl_get_reparse_point
        uint appExecLink = 0x8000001b;
        if (data.Length < 12 || data.Length % 2 != 0 || BinaryPrimitives.ReadUInt32LittleEndian(data) != appExecLink
            || BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != data.Length - 8)
        {
            return false;
        }
        ReadOnlySpan<char> fields = MemoryMarshal.Cast<byte, char>(data[12..]);
        string identity = "Microsoft.PowerShell_8wekyb3d8bbwe\0Microsoft.PowerShell_8wekyb3d8bbwe!App\0";
        if (!fields.StartsWith(identity, StringComparison.Ordinal))
        {
            return false;
        }
        ReadOnlySpan<char> target = fields[identity.Length..];
        int end = target.IndexOf('\0');
        if (end <= 0 || !char.IsAsciiLetter(target[0]) || !Path.IsPathFullyQualified(target[..end]))
        {
            return false;
        }
        ReadOnlySpan<char> package = Path.GetFileName(Path.GetDirectoryName(target[..end]));
        return package.StartsWith("Microsoft.PowerShell_7.", StringComparison.OrdinalIgnoreCase)
            && package.EndsWith("__8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(target[..end]).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetKnownFolderPath")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetKnownFolderPath(in Guid folder, uint flags, SafeAccessTokenHandle token, out IntPtr path);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize, Span<byte> output, int outputSize, out int bytes, IntPtr overlapped);
}
