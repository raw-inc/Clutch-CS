using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Processes;

/// <summary>Linux の保守処理では起動引数とサービスの停止状態を検証してからファイルを変更します。</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class LinuxInstallerStopTests
{
    /// <summary>同じ実行ファイルでも設定が違う場合は停止を通知せず、一致した場合は実際に終了を待ちます。</summary>
    /// <returns>別設定の保護と一致する起動回の終了確認です。</returns>
    [LinuxFact]
    public async Task CoreMustUseTheSelectedConfigurationBeforeRequestingStopAsync()
    {
        using MediaTestFiles files = new();
        using ApplicationProcessFixture application = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        string config = Directory.CreateDirectory(Path.Combine(files.Root, "config")).FullName;
        string core = Directory.CreateDirectory(Path.Combine(files.Root, "core")).FullName;
        File.Delete(Path.Combine(application.Root, "application-fixture.json"));
        foreach (string component in Directory.EnumerateFiles(application.Root))
        {
            File.Copy(component, Path.Combine(core, Path.GetFileName(component)));
        }
        string entry = Path.GetFileName(application.Definition.ExecutablePath);
        InstallationSettings settings = new(files.Root, files.Root, "cluster", "host", "peer", 1000, true, true,
            new("loopback", "127.0.0.1", "127.255.255.255", 47740), new(), true);
        InstallationRecord record = new(Guid.NewGuid(), settings, "fixture-" + Guid.NewGuid().ToString("N"), entry, "updater", "client", DateTimeOffset.UtcNow);
        InstallationPlatform platform = new();
        int requests = 0;
        Task Request(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests++;
            return Task.CompletedTask;
        }

        string executable = Path.Combine(core, entry);
        using Process other = await ProcessFileFixture.StartAsync(Path.Combine(config, "other.toml"), executable, timeout.Token).ConfigureAwait(true);
        try
        {
            ProcessIdentity foreign = ProcessOs.Identity(other);
            await Assert.ThrowsAsync<IOException>(() => platform.StopAsync(record, foreign, Request, timeout.Token)).ConfigureAwait(true);
            Assert.Equal(0, requests);
            Assert.False(other.HasExited);
        }
        finally
        {
            await ProcessFileFixture.StopAsync(other).ConfigureAwait(true);
        }
        using Process matched = await ProcessFileFixture.StartAsync(Path.Combine(config, "contents.toml"), executable, timeout.Token).ConfigureAwait(true);
        try
        {
            await platform.StopAsync(record, ProcessOs.Identity(matched), Request, timeout.Token).ConfigureAwait(true);
            Assert.Equal(1, requests);
            Assert.True(matched.HasExited);
        }
        finally
        {
            await ProcessFileFixture.StopAsync(matched).ConfigureAwait(true);
        }
    }

    /// <summary>主プロセスの交代を検出した後は、新たな停止要求を出しません。</summary>
    /// <returns>実体の再照合と停止後の検証です。</returns>
    [LinuxFact]
    public async Task SuccessorBeforeOrAfterStopIsNeverTargetedAsync()
    {
        using MediaTestFiles files = new();
        using ApplicationProcessFixture app = new(delayMilliseconds: 60000);
        using TestProcessHandles owner = new();
        string path = Path.Combine(files.Root, "test.service");
        StartupRegistration registration = new("test", app.Definition.ExecutablePath, ["--config", Path.Combine(files.Root, "contents.toml")], false, "test");
        await File.WriteAllTextAsync(path, UnixInstallation.RegistrationText(registration)).ConfigureAwait(true);
        Process original = new DefaultProcessPlatform().Start(app.Definition with { Arguments = registration.Arguments });
        ProcessIdentity identity = owner.Own(original);
        Process successor = new DefaultProcessPlatform().Start(app.Definition with { Arguments = ["--config", Path.Combine(files.Root, "other.toml")] });
        _ = owner.Own(successor);
        int stops = 0;
        int reads = 0;
        int switchAt = 2;
        async Task<string> Invoke(string[] args, CancellationToken token)
        {
            string show = "show";
            if (string.Equals(show, args[0], StringComparison.Ordinal))
            {
                int pid = ++reads < switchAt ? original.Id
                                             : successor.Id;
                return $"LoadState=loaded\nFragmentPath={path}\nDropInPaths=\nMainPID={pid}\nControlPID=0\nJob=\nActiveState=active\nSubState=running";
            }
            Assert.Equal("stop", args[0]);
            Assert.Equal(1, ++stops);
            Assert.Equal(identity, ProcessOs.Identity(original));
            await ProcessFileFixture.StopAsync(original).ConfigureAwait(true);
            return string.Empty;
        }

        LinuxServiceUnit unit = new(registration, path, Invoke);
        await Assert.ThrowsAsync<IOException>(() => unit.StopAsync(false)).ConfigureAwait(true);
        Assert.Equal(0, stops);
        Assert.False(original.HasExited);
        reads = 0;
        switchAt = 3;
        await Assert.ThrowsAsync<IOException>(() => unit.StopAsync(false)).ConfigureAwait(true);
        Assert.True(original.HasExited);
        Assert.Equal(1, stops);
        await Assert.ThrowsAsync<IOException>(() => unit.StopAsync(true)).ConfigureAwait(true);
        await Assert.ThrowsAsync<IOException>(() => unit.UnregisterAsync()).ConfigureAwait(true);
        Assert.False(successor.HasExited);
        Assert.Equal(1, stops);
        Assert.True(File.Exists(path));
    }
}
