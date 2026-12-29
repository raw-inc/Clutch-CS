using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Installer.Tests;

/// <summary>再起動を予約したサービスを停止済みと誤認しないことを確認します。</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class LinuxServiceUnitTests
{
    /// <summary>主プロセスがなくても自動再起動中、ジョブ待ち、照会不備ではファイルを変更しません。</summary>
    /// <returns>Core と Web クライアントの保守を開始できないことの確認です。</returns>
    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRestartBlocksRepairAndRemovalAsync(bool client)
    {
        using SetupFixture fixture = new();
        await fixture.InitializeAsync().ConfigureAwait(true);
        StartupRegistration registration = Registration(fixture, client);
        string path = Path.Combine(fixture.Root, registration.Name + ".service");
        string content = UnixInstallation.RegistrationText(registration);
        await File.WriteAllTextAsync(path, content).ConfigureAwait(true);
        foreach (string fields in new[]
        {
            "ActiveState=activating\nSubState=auto-restart\nJob=\nControlPID=0",
            "ActiveState=inactive\nSubState=dead\nJob=19\nControlPID=0",
            "ActiveState=deactivating\nSubState=stop-sigterm\nJob=\nControlPID=13",
            "ActiveState=active\nSubState=exited\nJob=\nControlPID=0",
            "ActiveState=inactive\nSubState=dead\nControlPID=0",
            "ActiveState=inactive\nSubState=dead\nControlPID=invalid\nJob=",
            "ActiveState=failed\nSubState=failed\nControlPID=0\nJob=42",
        })
        {
            LinuxServiceUnit unit = new(registration, path, (args, _) =>
            {
                Assert.Equal("show", args[0]);
                Assert.Equal(registration.Name + ".service", args[^1]);
                return Task.FromResult($"LoadState=loaded\nFragmentPath={path}\nDropInPaths=\nMainPID=0\n{fields}");
            });

            await Assert.ThrowsAsync<IOException>(() => unit.StopAsync(false)).ConfigureAwait(true);
            await Assert.ThrowsAsync<IOException>(() => unit.StopAsync(true)).ConfigureAwait(true);
            await Assert.ThrowsAsync<IOException>(() => unit.UnregisterAsync()).ConfigureAwait(true);
            Assert.Equal(content, await File.ReadAllTextAsync(path).ConfigureAwait(true));
        }
    }

    /// <summary>無効化の後に再起動が予約された場合にも unit を残します。</summary>
    /// <returns>停止確認後の登録解除と、再起動待ちに変化した場合の中断です。</returns>
    [LinuxTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task DisableRequiresAnotherStoppedSnapshotAsync(bool client, bool restart)
    {
        using SetupFixture fixture = new();
        await fixture.InitializeAsync().ConfigureAwait(true);
        StartupRegistration registration = Registration(fixture, client);
        string path = Path.Combine(fixture.Root, registration.Name + ".service");
        await File.WriteAllTextAsync(path, UnixInstallation.RegistrationText(registration)).ConfigureAwait(true);
        List<string> commands = [];
        LinuxServiceUnit unit = new(registration, path, (args, _) =>
        {
            commands.Add(args[0]);
            string state = "ActiveState=inactive\nSubState=dead";
            string disable = "disable";
            if (restart && commands.Contains(disable, StringComparer.Ordinal))
            {
                state = "ActiveState=activating\nSubState=auto-restart";
            }
            return Task.FromResult($"LoadState=loaded\nFragmentPath={path}\nDropInPaths=\nMainPID=0\nControlPID=0\nJob=\n{state}");
        });

        await unit.StopAsync(false).ConfigureAwait(true);
        Assert.DoesNotContain("stop", commands);
        commands.Clear();
        if (restart)
        {
            await Assert.ThrowsAsync<IOException>(() => unit.UnregisterAsync()).ConfigureAwait(true);
            Assert.Equal<string>(["show", "disable", "show"], commands);
            Assert.True(File.Exists(path));
        }
        else
        {
            await unit.UnregisterAsync().ConfigureAwait(true);
            Assert.Equal<string>(["show", "disable", "show", "daemon-reload"], commands);
            Assert.False(File.Exists(path));
        }
    }

    /// <summary>実際のサービス登録と同じ実行ファイル、設定と引数を使用します。</summary>
    /// <returns>試験専用の登録です。</returns>
    private static StartupRegistration Registration(SetupFixture fixture, bool client)
    {
        Guid id = Guid.NewGuid();
        if (client)
        {
            return StartupRegistration.ForClient(new(id, fixture.Root, "Clutch-CS.ClientHost", 5081, false, true, true));
        }
        return StartupRegistration.ForCore(new(id, fixture.Settings with { PerUser = false }, "Clutch-CS-" + id.ToString("N"),
            "Clutch-CS.CoreService", "updater", "client", DateTimeOffset.UtcNow));
    }
}
