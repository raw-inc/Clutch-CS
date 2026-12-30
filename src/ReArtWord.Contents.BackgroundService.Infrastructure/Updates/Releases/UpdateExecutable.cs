using System.ComponentModel;
using System.Runtime.InteropServices;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Local;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Releases;

/// <summary>更新処理が自分の権限で直接起動するファイルだけを検査します。</summary>
internal static partial class UpdateExecutable
{
    /// <summary>サービスの実行ユーザーはサービス管理側が決めます。DLL はランチャーが読み込むため実行属性は不要です。</summary>
    /// <returns>このプロセスが候補自体を直接起動する場合は true です。</returns>
    internal static bool DirectUnixEntry(LocalUpdateJob job)
        => (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && job.Options.ServiceKind == EUpdateServiceKind.DirectProcess && job.LauncherExecutablePath is null;

    /// <summary>所有者以外の実行ビットだけでは起動できるとは限らないため、起動側の実効 UID・GID で照会します。</summary>
    /// <returns>Unix では実行を許可されている通常ファイル、それ以外では従来の検証に任せます。</returns>
    internal static bool CanStart(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return true;
        }

        // AT_FDCWD と AT_EACCESS は Linux と Darwin の <fcntl.h> で値が異なります。
        // 権限を補ったり試しに起動したりせず、検査後の変更や実行形式の不備は本番の起動結果で扱います。
        int execute = 1;
        int currentDirectory = -100;
        int effective = 0x200;
        if (OperatingSystem.IsMacOS())
        {
            currentDirectory = -2;
            effective = 0x10;
        }
        return Path.IsPathFullyQualified(path) && File.Exists(path) && CheckAccess(currentDirectory, path, execute, effective) == 0;
    }

    /// <summary>シェルを介さない直接起動で、OS が実行前に拒否した場合だけ旧版へ戻せます。</summary>
    /// <returns>ENOENT（インタープリター不在を含む）、ENOEXEC、EACCES のいずれかなら true です。</returns>
    internal static bool Rejected(Win32Exception error)
        => (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && error.NativeErrorCode is 2 or 8 or 13;

    /// <summary>呼び出し元の実効権限で実行可否を問い合わせます。</summary>
    /// <returns>アクセスが許可されていれば 0 です。</returns>
    [LibraryImport("libc", EntryPoint = "faccessat", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int CheckAccess(int directory, string path, int mode, int flags);
}
