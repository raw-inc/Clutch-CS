using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

/// <summary>systemd の登録、実行中の起動回、再起動待ちをまとめて確認します。</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxServiceUnit(StartupRegistration record, string path, Func<string[], CancellationToken, Task<string>> invoke)
{
    private readonly string unit = record.Name + ".service";

    /// <summary>同名の別ユニットとドロップインを検出します。</summary>
    /// <returns>登録状態の確認です。</returns>
    internal async Task CheckRegistrationAsync(bool registered, CancellationToken cancellationToken = default)
    {
        _ = await ReadAsync(registered, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>既に停止を要求した実体の後継や、再起動待ちのサービスには停止を要求しません。</summary>
    /// <returns>操作後の停止確認です。</returns>
    internal async Task StopAsync(bool expectStopped, CancellationToken cancellationToken = default)
    {
        bool registered = File.Exists(path);
        Status status = await ReadAsync(registered, cancellationToken).ConfigureAwait(false);
        if (status.Running)
        {
            if (!registered || expectStopped)
            {
                throw new IOException("A new service process is running. Files were retained.");
            }
            using Process current = Process.GetProcessById(status.MainPid);
            ProcessIdentity identity = ProcessOs.Identity(current);
            if (!await LinuxInstallation.MatchesAsync(record, current, cancellationToken).ConfigureAwait(false)
                || await ReadAsync(true, cancellationToken).ConfigureAwait(false) != status
                || current.HasExited || ProcessOs.Identity(current) != identity)
            {
                throw new IOException("The service owner changed. No stop was requested.");
            }
            _ = await invoke(["stop", unit], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            status.RequireStopped();
        }
        (await ReadAsync(registered, cancellationToken).ConfigureAwait(false)).RequireStopped();
    }

    /// <summary>disable の前後に停止を確認し、再起動が保留されている場合はファイルを残します。</summary>
    /// <returns>登録解除の完了です。</returns>
    internal async Task UnregisterAsync(CancellationToken cancellationToken = default)
    {
        bool registered = File.Exists(path);
        (await ReadAsync(registered, cancellationToken).ConfigureAwait(false)).RequireStopped();
        if (!registered)
        {
            return;
        }
        _ = await invoke(["disable", unit], cancellationToken).ConfigureAwait(false);
        (await ReadAsync(true, cancellationToken).ConfigureAwait(false)).RequireStopped();
        File.Delete(path);
        _ = await invoke(["daemon-reload"], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>一度の show で同じ時点の主プロセス、制御プロセス、ジョブと状態を取得します。</summary>
    /// <returns>所有する登録の状態です。項目が欠けた出力は拒否します。</returns>
    private async Task<Status> ReadAsync(bool registered, CancellationToken cancellationToken = default)
    {
        string fields = "--property=FragmentPath,DropInPaths,LoadState,ActiveState,SubState,MainPID,ControlPID,Job";
        string output = await invoke(["show", "--all", fields, "--", unit], cancellationToken).ConfigureAwait(false);
        UnixInstallation.VerifyOwnership(record, path);
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0 || !values.TryAdd(line[..separator], line[(separator + 1)..]))
            {
                throw new IOException("Invalid systemd response.");
            }
        }
        string expected = registered ? "loaded"
                                     : "not-found";
        string fragment = registered ? path
                                     : string.Empty;
        string loadState = Get("LoadState");
        string source = Get("FragmentPath");
        string overrides = Get("DropInPaths");
        if (File.Exists(path) != registered || !string.Equals(loadState, expected, StringComparison.Ordinal)
            || !string.Equals(source, fragment, StringComparison.Ordinal) || overrides.Length != 0)
        {
            throw new IOException("The systemd registration does not match this installation.");
        }
        return new(Get("ActiveState"), Get("SubState"), Pid("MainPID"), Pid("ControlPID"), Get("Job"));

        string Get(string key) => values.GetValueOrDefault(key) ?? throw new IOException("Incomplete systemd response.");

        int Pid(string key)
        {
            if (!int.TryParse(Get(key), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                throw new IOException("Invalid systemd process ID.");
            }
            return pid;
        }
    }

    /// <summary>主プロセスが消えた後も、再起動待ちや停止処理中は入れ替えを許可しません。</summary>
    private sealed record Status(string Active, string Sub, int MainPid, int ControlPid, string Job)
    {
        /// <summary>起動済みで、ほかのジョブの進行中ではない状態です。</summary>
        internal bool Running => 0 < MainPid && this is { Active: "active", Sub: "running", ControlPid: 0, Job.Length: 0 };

        /// <summary>停止済みか、再起動の予定がない失敗状態であることを確認します。</summary>
        internal void RequireStopped()
        {
            bool terminal = (Active, Sub) is ("inactive", "dead") or ("failed", "failed");
            if (!terminal || MainPid != 0 || ControlPid != 0 || Job.Length != 0)
            {
                throw new IOException("The service stop is unconfirmed. Files were retained.");
            }
        }
    }
}
