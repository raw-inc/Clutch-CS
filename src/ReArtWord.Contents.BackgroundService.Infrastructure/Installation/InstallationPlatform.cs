using System.Diagnostics;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes.Commands;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

/// <summary>実サービス登録、正常起動確認と対象processの停止を扱います。</summary>
public sealed class InstallationPlatform : IInstallationPlatform
{
    private static string ProcessIdentityCapability => "supportsProcessIdentity";
    private JsonElement preflight;
    private ProcessIdentity? launched;

    /// <summary>Windows のサービス配置を保護し、ユーザー導入では本人の書込み権限を保ちます。</summary>
    public void PrepareDirectory(string path, bool perUser, bool privateData = false, bool recursive = false)
    {
        if (OperatingSystem.IsLinux())
        {
            LinuxInstallation.PrepareDirectory(InstallationFiles.Root(path), perUser, privateData);
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(InstallationFiles.Root(path));
            return;
        }
        if (recursive)
        {
            WindowsInstallationSecurity.ProtectTree(path, perUser, privateData);
            return;
        }
        WindowsInstallationSecurity.PrepareDirectory(path, perUser, privateData);
    }

    /// <summary>利用可能なクライアントを照会します。</summary>
    /// <returns>既存の導入です。</returns>
    public Task<WebClientInstallation?> FindWebClientAsync(CancellationToken cancellationToken = default) => WebClientCatalog.FindAsync(cancellationToken);

    /// <summary>クライアントをPC共通または現在のユーザーの領域へ配置します。</summary>
    /// <returns>クライアントの導入先です。</returns>
    public string WebClientRoot(bool perUser) => WebClientCatalog.DefaultRoot(perUser);

    /// <summary>所有を確認したクライアントだけを停止します。</summary>
    /// <returns>停止完了です。</returns>
    public Task StopWebClientAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return WebClientStartup.StopAsync(client, cancellationToken);
    }

    /// <summary>OS実体とHTTP応答を導入記録に照合します。</summary>
    /// <returns>現在動作している対象です。</returns>
    public Task<WebClientUpdateInfo> InspectWebClientAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
        => WebClientUpdateProbe.ReadAsync(client, cancellationToken);

    /// <summary>この利用者の登録を更新し、元の起動方式で開始します。</summary>
    /// <returns>起動とHTTP応答確認です。</returns>
    public async Task StartWebClientAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
    {
        await RegisterWebClientAsync(client, cancellationToken).ConfigureAwait(false);
        if (!client.RunAsService)
        {
            await WebClientStartup.RegisterAsync(client, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>クライアントの独立した導入を記録します。</summary>
    /// <returns>導入記録と自動起動の登録です。</returns>
    public async Task RegisterWebClientAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.RunAsService)
        {
            PrepareDirectory(client.Root, perUser: false, recursive: true);
        }
        WebClientCatalog.Register(client);
        if (client.RunAsService)
        {
            await WebClientStartup.RegisterAsync(client, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>指定したクライアントの記録だけを解除します。</summary>
    /// <returns>起動登録と導入記録の解除です。</returns>
    public async Task UnregisterWebClientAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.RunAsService || OperatingSystem.IsLinux())
        {
            await WebClientStartup.UnregisterAsync(client, cancellationToken).ConfigureAwait(false);
        }
        WebClientCatalog.Remove(client);
    }

    /// <summary>配置に対応するOS操作を行います。</summary>
    /// <returns>OS側で確認した完了です。</returns>
    public Task RegisterAsync(InstallationRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (OperatingSystem.IsWindows())
        {
            return WindowsInstallation.RegisterAsync(record, cancellationToken);
        }
        return UnixInstallation.RegisterAsync(StartupRegistration.ForCore(record), cancellationToken);
    }

    /// <summary>配置に対応するOS操作を行います。</summary>
    /// <returns>OS側で確認した完了です。</returns>
    public async Task StartAsync(InstallationRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        launched = null;
        preflight = await VerifyProcessAsync(record, false, cancellationToken).ConfigureAwait(false);
        bool verifyIdentity = preflight.TryGetProperty(ProcessIdentityCapability, out JsonElement supported) && supported.GetBoolean();
        if (!record.Settings.PerUser)
        {
            if (verifyIdentity && !OperatingSystem.IsMacOS() && await InstallationLaunchIdentity.ServicePidAsync(record.ServiceName, cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new InvalidOperationException("このサービスには既に実行中のプロセスがあります。");
            }
            if (OperatingSystem.IsWindows())
            {
                await WindowsInstallation.StartAsync(record, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await UnixInstallation.StartAsync(StartupRegistration.ForCore(record), cancellationToken).ConfigureAwait(false);
            }
            if (verifyIdentity)
            {
                launched = await InstallationLaunchIdentity.WaitForServiceAsync(record.ServiceName, cancellationToken).ConfigureAwait(false);
            }
            return;
        }
        ProcessStartInfo start = new(Path.Combine(record.Settings.Root, "core", record.CoreEntryPoint))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.Combine(record.Settings.Root, "core"),
        };

        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(Path.Combine(record.Settings.Root, "config", "contents.toml"));
        using Process process = Process.Start(start) ?? throw new IOException("The installed service could not start.");
        if (verifyIdentity)
        {
            launched = ProcessOs.Identity(process);
        }
    }

    /// <summary>配置に対応するOS操作を行います。</summary>
    /// <returns>OS側で確認した完了です。</returns>
    public Task StopAsync(InstallationRecord record, ProcessIdentity? process, CancellationToken cancellationToken = default)
        => StopAsync(record, process, static _ => Task.CompletedTask, cancellationToken);

    /// <summary>停止要求で対象が終了する前にハンドルを確保します。</summary>
    /// <returns>要求の公開と、対象実体の終了確認です。</returns>
    public async Task StopAsync(InstallationRecord record, ProcessIdentity? process, Func<CancellationToken, Task> requestStop, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(requestStop);
        if (OperatingSystem.IsLinux() && process is not null)
        {
            StartupRegistration coreRegistration = StartupRegistration.ForCore(record);
            UnixInstallation.VerifyOwnership(coreRegistration);
            using Process? candidate = ProcessOs.Open(process);
            if (candidate is null || !await LinuxInstallation.MatchesAsync(coreRegistration, candidate, cancellationToken).ConfigureAwait(false))
            {
                throw new IOException("The Core configuration could not be verified. No stop was requested.");
            }
        }
        using Process? original = ProcessOs.Open(process);
        if (OperatingSystem.IsLinux() && process is not null)
        {
            StartupRegistration registration = StartupRegistration.ForCore(record);
            if (original is null || !InstallationProcesses.TryHold(original, registration.Executable)
                || (!record.Settings.PerUser && await InstallationLaunchIdentity.ServicePidAsync(registration.Name, cancellationToken).ConfigureAwait(false) != process.ProcessId))
            {
                throw new IOException("The installed Core process could not be verified. No stop was requested.");
            }
        }
        await requestStop(cancellationToken).ConfigureAwait(false);
        if (original is not null && process is not null)
        {
            EOutcome stopped = await ProcessOs.StopAsync(original, process, EProcessStopPolicy.WaitForManual, (int)InstallationDefaults.StopTimeout.TotalMilliseconds,
                new DefaultProcessPlatform(), cancellationToken).ConfigureAwait(false);
            if (stopped != EOutcome.Succeeded)
            {
                throw new IOException("The original process has not stopped. Files were retained.");
            }
        }
        if (!record.Settings.PerUser)
        {
            if (OperatingSystem.IsWindows())
            {
                await WindowsInstallation.StopAsync(record, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await UnixInstallation.StopAsync(StartupRegistration.ForCore(record), process is not null, cancellationToken).ConfigureAwait(false);
            }
        }

        StartupRegistration core = StartupRegistration.ForCore(record);
        if (OperatingSystem.IsLinux() && record.Settings.PerUser && process is null)
        {
            await LinuxInstallation.StopUserAsync(core, cancellationToken).ConfigureAwait(false);
        }
        if (InstallationProcesses.InUse(core.Executable))
        {
            throw new IOException("A process still uses this installation. Close it and retry Repair.");
        }
        await InstallationProcesses.StopClientAsync(record, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>配置に対応するOS操作を行います。</summary>
    /// <returns>OS側で確認した完了です。</returns>
    public Task UnregisterAsync(InstallationRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (OperatingSystem.IsWindows())
        {
            return WindowsInstallation.UnregisterAsync(record, cancellationToken);
        }
        return UnixInstallation.UnregisterAsync(StartupRegistration.ForCore(record), cancellationToken);
    }

    /// <summary>配置に対応するOS操作を行います。</summary>
    /// <returns>OS側で確認した完了です。</returns>
    public async Task VerifyAsync(InstallationRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        _ = await VerifyProcessAsync(record, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>既存Updaterの同一検証を登録前後で使用します。</summary>
    /// <returns>検証結果の固定入力です。</returns>
    private async Task<JsonElement> VerifyProcessAsync(InstallationRecord record, bool ready, CancellationToken cancellationToken = default)
    {
        string request = Path.Combine(record.Settings.Root, "logs", "verify-" + Guid.NewGuid().ToString("N") + ".json");
        Dictionary<string, object?> body = new(StringComparer.Ordinal)
        {
            ["configurationPath"] = Path.Combine(record.Settings.Root, "config", "contents.toml"),
            ["manifestPath"] = Path.Combine(record.Settings.Root, "core", "release-manifest.json"),
            ["checkReady"] = ready, ["timeoutMilliseconds"] = (int)InstallationDefaults.ReadyTimeout.TotalMilliseconds,
        };

        if (ready)
        {
            body["configurationHash"] = preflight.GetProperty("configurationHash").GetString();
            body["manifestHash"] = preflight.GetProperty("manifestHash").GetString();
            body["startedAfter"] = preflight.GetProperty("startedAfter").GetDateTimeOffset();
            if (preflight.TryGetProperty(ProcessIdentityCapability, out JsonElement supported) && supported.GetBoolean())
            {
                body["expectedProcess"] = launched ?? throw new InvalidOperationException("今回の起動に対応するプロセスを確認できません。");
            }
        }
        await InstallationFiles.WriteAsync(request, body, cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InstallationDefaults.ReadyTimeout + InstallationDefaults.StopTimeout);
        string output = await BoundedProcessRunner.RunAsync(Path.Combine(record.Settings.Root, "updater", record.UpdaterEntryPoint), ["--verify-install", request], timeout.Token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.ChangeExtension(request, ".result.json"), output, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(output, ContractJson.Options);
    }
}
