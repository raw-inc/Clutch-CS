using System.Security;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Runtime.Processes.Commands;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

/// <summary>Linux/macOSで利用可能な自動起動方式を提供します。</summary>
internal static class UnixInstallation
{
    /// <summary>OSごとの登録ファイルを新規作成します。</summary>
    /// <returns>登録完了です。</returns>
    internal static async Task RegisterAsync(StartupRegistration record, CancellationToken cancellationToken = default)
    {
        string path = RegistrationPath(record);
        if (File.Exists(path))
        {
            VerifyOwnership(record);
        }
        else
        {
            if (OperatingSystem.IsLinux() && !record.PerUser)
            {
                await Systemd(record).CheckRegistrationAsync(false, cancellationToken).ConfigureAwait(false);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using StreamWriter writer = new(stream);
            await writer.WriteAsync(RegistrationText(record).AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        // 以前の登録が enable で中断した場合も、明示した修復で同じ登録を有効にします。
        if (OperatingSystem.IsLinux() && !record.PerUser)
        {
            await RunAsync("/usr/bin/systemctl", ["daemon-reload"], cancellationToken).ConfigureAwait(false);
            await Systemd(record).CheckRegistrationAsync(true, cancellationToken).ConfigureAwait(false);
            string unit = record.Name + ".service";
            await RunAsync("/usr/bin/systemctl", ["enable", unit], cancellationToken).ConfigureAwait(false);
            string enabled = await InspectAsync(["is-enabled", unit], cancellationToken).ConfigureAwait(false);
            string expected = "enabled";
            if (!string.Equals(expected, enabled, StringComparison.Ordinal))
            {
                throw new IOException("The systemd service is not enabled.");
            }
        }
    }

    /// <summary>登録済みsystem serviceを起動します。</summary>
    /// <returns>起動要求完了です。</returns>
    internal static async Task StartAsync(StartupRegistration record, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsLinux())
        {
            VerifyOwnership(record);
            await Systemd(record).CheckRegistrationAsync(true, cancellationToken).ConfigureAwait(false);
            await RunAsync("/usr/bin/systemctl", ["start", record.Name + ".service"], cancellationToken).ConfigureAwait(false);
            return;
        }
        await RunAsync("/bin/launchctl", ["bootstrap", "system", RegistrationPath(record)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>登録済みsystem serviceを停止します。</summary>
    /// <returns>停止要求完了です。</returns>
    internal static Task StopAsync(StartupRegistration record, CancellationToken cancellationToken = default)
        => StopAsync(record, false, cancellationToken);

    /// <summary>既に停止を要求した Core の後継プロセスには停止を要求しません。</summary>
    /// <returns>サービスの停止確認です。</returns>
    internal static async Task StopAsync(StartupRegistration record, bool expectStopped, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsLinux())
        {
            await Systemd(record).StopAsync(expectStopped, cancellationToken).ConfigureAwait(false);
            return;
        }
        VerifyOwnership(record);
        await RunAsync("/bin/launchctl", ["bootout", "system/" + record.Name], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>自身の登録ファイルを削除します。</summary>
    /// <returns>削除完了です。</returns>
    internal static async Task UnregisterAsync(StartupRegistration record, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsLinux() && !record.PerUser)
        {
            await Systemd(record).UnregisterAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        VerifyOwnership(record);
        File.Delete(RegistrationPath(record));
    }

    /// <summary>systemd の照会と操作に同じ登録先とタイムアウトを使います。</summary>
    /// <returns>登録単位の操作です。</returns>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static LinuxServiceUnit Systemd(StartupRegistration record) => new(record, RegistrationPath(record), InspectAsync);

    /// <summary>OSごとの固定登録先です。</summary>
    /// <returns>絶対パスです。</returns>
    private static string RegistrationPath(StartupRegistration record)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsLinux())
        {
            if (record.PerUser)
            {
                string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? string.Empty;
                if (!Path.IsPathFullyQualified(config))
                {
                    config = Path.Combine(home, ".config");
                }
                string legacy = Path.Combine(home, ".config", "autostart", record.Name + ".desktop");
                string current = Path.Combine(config, "autostart", record.Name + ".desktop");
                if (!File.Exists(current) && File.Exists(legacy))
                {
                    return legacy;
                }
                return current;
            }
            return "/etc/systemd/system/" + record.Name + ".service";
        }
        if (OperatingSystem.IsMacOS())
        {
            if (record.PerUser)
            {
                return Path.Combine(home, "Library", "LaunchAgents", record.Name + ".plist");
            }
            return "/Library/LaunchDaemons/" + record.Name + ".plist";
        }
        throw new PlatformNotSupportedException("This operating system has no automatic startup adapter.");
    }

    /// <summary>任意shell展開を含まない登録内容を生成します。</summary>
    /// <returns>unit、desktop entryまたはplistです。</returns>
    internal static string RegistrationText(StartupRegistration record)
    {
        string executable = record.Executable;
        string arguments = string.Concat(record.Arguments.Select(argument => "<string>" + SecurityElement.Escape(argument) + "</string>"));
        if (OperatingSystem.IsMacOS())
        {
            string keepAlive = "";
            if (!record.PerUser)
            {
                keepAlive = "<key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>";
            }
            return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>Label</key><string>{record.Name}</string><key>ProgramArguments</key><array><string>{SecurityElement.Escape(executable)}</string>{arguments}</array><key>RunAtLoad</key><true/>{keepAlive}</dict></plist>";
        }
        string command = Quote(executable) + " " + string.Join(" ", record.Arguments.Select(QuoteArgument));
        if (record.PerUser)
        {
            return "[Desktop Entry]\nType=Application\nName=Clutch-CS\nExec=" + command + "\nTerminal=false\n";
        }
        return "[Unit]\nDescription=Clutch-CS\nAfter=network-online.target\nStartLimitIntervalSec=0\n[Service]\nType=notify\nExecStart=" + command + "\nRestart=on-failure\nRestartSec=10s\n[Install]\nWantedBy=multi-user.target\n";
    }

    /// <summary>別用途の登録ファイルを削除しません。</summary>
    internal static void VerifyOwnership(StartupRegistration record) => VerifyOwnership(record, RegistrationPath(record));

    /// <summary>指定した登録先の所有者と内容を照合します。</summary>
    internal static void VerifyOwnership(StartupRegistration record, string path)
    {
        if (OperatingSystem.IsLinux() && File.Exists(path))
        {
            LinuxInstallation.RequireOwner(path);
        }
        if (File.Exists(path) && !string.Equals(File.ReadAllText(path), RegistrationText(record), StringComparison.Ordinal))
        {
            throw new IOException("The startup registration has changed. Review it before removal.");
        }
    }

    /// <summary>管理コマンドの終了コードと標準出力を確認します。</summary>
    /// <returns>前後の空白を除いた照会結果です。</returns>
    private static async Task<string> InspectAsync(string[] arguments, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InstallationDefaults.StopTimeout);
        return (await BoundedProcessRunner.RunAsync("/usr/bin/systemctl", arguments, timeout.Token).ConfigureAwait(false)).Trim();
    }

    /// <summary>既存のCore登録と同じ引用方法を維持します。</summary>
    /// <returns>引用済み引数です。</returns>
    private static string QuoteArgument(string value)
    {
        string prefix = "--";
        if (value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return value;
        }
        return Quote(value);
    }

    /// <summary>systemd/desktop entryの引用規則へ変換します。</summary>
    /// <returns>引用済み引数です。</returns>
    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal) + "\"";

    /// <summary>管理commandへ有限時間を設定します。</summary>
    /// <returns>command完了です。</returns>
    private static async Task RunAsync(string executable, string[] arguments, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InstallationDefaults.StopTimeout);
        _ = await BoundedProcessRunner.RunAsync(executable, arguments, timeout.Token).ConfigureAwait(false);
    }
}
