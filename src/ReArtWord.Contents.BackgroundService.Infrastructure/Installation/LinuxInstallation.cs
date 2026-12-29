using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

/// <summary>Linux の導入範囲と所有者を、実際の UID と配置先で確認します。</summary>
[SupportedOSPlatform("linux")]
internal static partial class LinuxInstallation
{
    internal static string SystemRoot => "/var/lib/Clutch-CS";

    /// <summary>既存の権限を緩めず、他の利用者のディレクトリには配置しません。</summary>
    internal static void PrepareDirectory(string path, bool perUser, bool privateData)
    {
        uint user = EffectiveUser();
        string shared = SystemRoot + Path.DirectorySeparatorChar;
        string kit = "/usr/lib/clutch-cs";
        string source = kit + Path.DirectorySeparatorChar;
        if (!perUser && (user != 0 || !path.StartsWith(shared, StringComparison.Ordinal) && !string.Equals(path, SystemRoot, StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException("A system installation requires administrator access under /var/lib/Clutch-CS.");
        }
        if (path.StartsWith(source, StringComparison.Ordinal) || string.Equals(path, kit, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Choose a destination outside the distribution kit.");
        }
        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!privateData && !perUser)
        {
            mode |= UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        }
        if (!perUser)
        {
            // 上位の配置先を一般ユーザーが差し替えられる場合は、サービス用のファイルを作成しません。
            DirectoryInfo? parent = Directory.GetParent(path);
            while (parent is not null && parent.FullName.StartsWith(SystemRoot, StringComparison.Ordinal))
            {
                if (parent.Exists)
                {
                    RequireOwner(parent.FullName);
                }
                parent = parent.Parent;
            }
        }
        Directory.CreateDirectory(path, mode);
        RequireOwner(path);
        if (privateData)
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    /// <summary>リンク先や所有者の違う登録を、同じ名前だけで変更しません。</summary>
    internal static void RequireOwner(string path)
    {
        int currentDirectory = -100;
        int noFollow = 0x100;
        uint typeModeOwner = 0x0b;
        if (Stat(currentDirectory, path, noFollow, typeModeOwner, out LinuxStat status) != 0 || (status.Mask & typeModeOwner) != typeModeOwner
            || status.UserId != EffectiveUser() || (status.Mode & 0xf000) == 0xa000
            || status.UserId == 0 && (status.Mode & 0x12) != 0)
        {
            throw new UnauthorizedAccessException("The installation owner could not be verified.");
        }
    }

    /// <summary>サービス登録と同じ実行物・設定を使うことを、停止要求より前に確認します。</summary>
    /// <returns>取得済みのプロセスと登録が対応する場合だけ true です。</returns>
    internal static async Task<bool> MatchesAsync(StartupRegistration record, Process process, CancellationToken cancellationToken = default)
    {
        if (!InstallationProcesses.TryHold(process, record.Executable))
        {
            return false;
        }
        RequireOwner("/proc/" + process.Id.ToString(CultureInfo.InvariantCulture));
        ProcessIdentity identity = ProcessOs.Identity(process);
        string[]? actual = await ProcessArguments.ReadAsync(process.Id, cancellationToken).ConfigureAwait(false);
        if (actual is null || !SameArguments(record.Arguments, actual))
        {
            return false;
        }
        return !process.HasExited && ProcessOs.Identity(process) == identity;
    }

    /// <summary>Web クライアントの手動起動と更新後の引数順の違いを許し、保存先と URL は固定します。</summary>
    /// <returns>同じ起動設定に対応する引数なら true です。</returns>
    private static bool SameArguments(string[] expected, string[] actual)
    {
        if (actual.SequenceEqual(expected, StringComparer.Ordinal))
        {
            return true;
        }
        if (expected.Length != 4)
        {
            return false;
        }
        return actual switch
        {
            ["--listen", string url, "--state", string state] => string.Equals(state, expected[1], StringComparison.Ordinal) && string.Equals(url, expected[3], StringComparison.Ordinal),
            ["manual-host", "--state", string state, "--appearance", _, "--listen", string url] => string.Equals(state, expected[1], StringComparison.Ordinal) && string.Equals(url, expected[3], StringComparison.Ordinal),
            ["--state", string state, "--appearance", _, "--listen", string url] => string.Equals(state, expected[1], StringComparison.Ordinal) && string.Equals(url, expected[3], StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>同じ実行ファイルを別のプロファイルでも使っていれば、削除や入れ替えを中止します。</summary>
    /// <returns>対象の停止と実行ファイルの解放確認です。</returns>
    internal static async Task StopUserAsync(StartupRegistration record, CancellationToken cancellationToken = default)
    {
        UnixInstallation.VerifyOwnership(record);
        Process[] candidates = InstallationProcesses.Candidates(record.Executable);
        List<(Process Handle, ProcessIdentity Identity)> targets = [];
        try
        {
            foreach (Process process in candidates)
            {
                if (!InstallationProcesses.TryHold(process, record.Executable))
                {
                    continue;
                }
                ProcessIdentity identity = ProcessOs.Identity(process);
                if (!await MatchesAsync(record, process, cancellationToken).ConfigureAwait(false))
                {
                    throw new IOException("A different process uses the same installation. Close it before maintenance.");
                }
                targets.Add((process, identity));
            }
            foreach ((Process process, ProcessIdentity identity) in targets)
            {
                EOutcome result = await ProcessOs.StopAsync(process, identity, EProcessStopPolicy.WaitForManual, (int)InstallationDefaults.StopTimeout.TotalMilliseconds,
                    new DefaultProcessPlatform(), cancellationToken).ConfigureAwait(false);
                if (result != EOutcome.Succeeded)
                {
                    throw new IOException("The installed process did not stop. Files were retained.");
                }
            }
        }
        finally
        {
            foreach (Process process in candidates)
            {
                process.Dispose();
            }
        }
        if (InstallationProcesses.InUse(record.Executable))
        {
            throw new IOException("A process still uses this installation.");
        }
    }

    /// <summary>Linux の statx から有効項目、所有者とファイル種別だけを読み取ります。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint UserId;
        [FieldOffset(28)] internal ushort Mode;

        /// <summary>パスを含めず所有者だけを示します。</summary>
        /// <returns>所有者の UID です。</returns>
        public override readonly string ToString() => UserId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>実効ユーザーを照会します。</summary>
    /// <returns>現在の実効 UID です。</returns>
    [LibraryImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint EffectiveUser();

    /// <summary>名前解決の最終要素でリンクをたどらずに所有者を取得します。</summary>
    /// <returns>成功時は 0 です。</returns>
    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Stat(int directory, string path, int flags, uint mask, out LinuxStat status);
}
