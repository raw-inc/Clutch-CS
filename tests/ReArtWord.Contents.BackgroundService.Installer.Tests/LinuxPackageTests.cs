using System.Net;
using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Installer.Services;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Installer.Tests;

/// <summary>使い捨てのホームで実際の配布物、起動登録、UDP と HTTP の応答を確認します。</summary>
public sealed class LinuxPackageTests
{
    /// <summary>クライアントを残して Core を修復・削除し、最後にクライアントだけを削除します。</summary>
    /// <returns>独立した各処理の完了です。</returns>
    [LinuxPackageFact]
    public async Task UserCanRepairAndRemoveCoreWithoutStoppingTheClient()
    {
        string home = Environment.GetEnvironmentVariable("CLUTCH_TEST_LINUX_HOME")!;
        string package = Environment.GetEnvironmentVariable("CLUTCH_TEST_LINUX_PACKAGE")!;
        Assert.Equal(home, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Assert.Equal(Path.Combine(home, "config"), Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        Assert.Equal(Path.Combine(home, "data"), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Assert.StartsWith(home + "/", WebClientCatalog.DefaultRoot(true), StringComparison.Ordinal);
        Assert.StartsWith(home + "/", SetupWorkspace.DirectoryFor(Guid.NewGuid()), StringComparison.Ordinal);
        string entries = Path.Combine(home, "config", "autostart");
        Assert.False(Directory.Exists(entries));
        Assert.False(Directory.Exists(WebClientCatalog.DefaultRoot(true)));
        Assert.False(Directory.Exists(WebClientCatalog.DefaultRoot(false)));
        using SetupFixture fixture = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        await fixture.InitializeAsync(timeout.Token).ConfigureAwait(true);
        string updater = Path.Combine(package, "updater");
        string cluster = "test-" + Guid.NewGuid().ToString("N");
        InstallationSettings settings = fixture.Settings with
        {
            Root = InstallationPolicy.DefaultRoot(cluster, true), PackageRoot = package, ClusterId = cluster, HostId = Environment.MachineName,
            Network = fixture.Settings.Network with { Port = FreePort(SocketType.Dgram, ProtocolType.Udp) },
            WebClient = new(true, FreePort(SocketType.Stream, ProtocolType.Tcp)),
        };

        SetupResult installed = await InstallerOperations.InstallClientAsync(new(Guid.NewGuid(), settings), updater, cancellationToken: timeout.Token).ConfigureAwait(true);
        AssertSucceeded(installed);
        WebClientInstallation client = Assert.IsType<WebClientInstallation>(installed.WebClient);
        WebClientUpdateInfo first = await WebClientUpdateProbe.ReadAsync(client, timeout.Token).ConfigureAwait(true);
        Assert.Single(Directory.GetFiles(entries, "*.desktop"));
        settings = settings with { WebClient = new(false, client.Port, client.Root) };
        AssertSucceeded(await InstallerOperations.LocalAsync(new(Guid.NewGuid(), ESetupAction.Install, settings), updater, cancellationToken: timeout.Token).ConfigureAwait(true));
        InstallationRecord record = await InstallationFiles.ReadAsync(settings.Root, timeout.Token).ConfigureAwait(true);
        Assert.Equal(2, Directory.GetFiles(entries, "*.desktop").Length);
        SetupJob repair = new(Guid.NewGuid(), ESetupAction.Reinstall, settings, record.InstallationId);
        AssertSucceeded(await InstallerOperations.LocalAsync(repair, updater, cancellationToken: timeout.Token).ConfigureAwait(true));
        record = await InstallationFiles.ReadAsync(settings.Root, timeout.Token).ConfigureAwait(true);
        SetupJob remove = new(Guid.NewGuid(), ESetupAction.Uninstall, settings, record.InstallationId, KeepDatabase: false, KeepConfiguration: false, SurvivorConfirmed: true);
        AssertSucceeded(await InstallerOperations.LocalAsync(remove, updater, cancellationToken: timeout.Token).ConfigureAwait(true));
        Assert.Single(Directory.GetFiles(entries, "*.desktop"));
        Assert.Equal(first.Health.Process, (await WebClientUpdateProbe.ReadAsync(client, timeout.Token).ConfigureAwait(true)).Health.Process);
        await RemoveAndRestoreAsync(settings, client, updater, entries, timeout.Token).ConfigureAwait(true);
    }

    /// <summary>別の引数の登録は残し、正しい登録に戻した後だけ削除します。</summary>
    /// <returns>設定を保持した再導入と完全削除の検証です。</returns>
    private static async Task RemoveAndRestoreAsync(InstallationSettings settings, WebClientInstallation client, string updater, string entries, CancellationToken cancellationToken = default)
    {
        WebClientInstallation otherProfile = client with { InstallationId = Guid.NewGuid() };
        await Assert.ThrowsAsync<IOException>(() => WebClientStartup.StopAsync(otherProfile, cancellationToken)).ConfigureAwait(true);
        _ = await WebClientUpdateProbe.ReadAsync(client, cancellationToken).ConfigureAwait(true);
        string entry = Assert.Single(Directory.GetFiles(entries, "*.desktop"));
        string original = await File.ReadAllTextAsync(entry, cancellationToken).ConfigureAwait(true);
        string other = original.Replace(WebClientStartup.StateDirectory(client), settings.Root, StringComparison.Ordinal);
        Assert.NotEqual(original, other);
        await File.WriteAllTextAsync(entry, other, cancellationToken).ConfigureAwait(true);
        await Assert.ThrowsAsync<IOException>(() => WebClientStartup.StopAsync(client, cancellationToken)).ConfigureAwait(true);
        _ = await WebClientUpdateProbe.ReadAsync(client, cancellationToken).ConfigureAwait(true);
        await File.WriteAllTextAsync(entry, original, cancellationToken).ConfigureAwait(true);
        string sentinel = Path.Combine(WebClientStartup.StateDirectory(client), "retained.txt");
        await File.WriteAllTextAsync(sentinel, "keep", cancellationToken).ConfigureAwait(true);
        AssertSucceeded(await InstallerOperations.RemoveClientAsync(new(Guid.NewGuid(), client, true), updater, cancellationToken: cancellationToken).ConfigureAwait(true));
        Assert.True(File.Exists(sentinel));
        Assert.Empty(Directory.GetFiles(entries, "*.desktop"));
        InstallationSettings again = settings with { WebClient = new(true, client.Port) };
        SetupResult result = await InstallerOperations.InstallClientAsync(new(Guid.NewGuid(), again), updater, cancellationToken: cancellationToken).ConfigureAwait(true);
        AssertSucceeded(result);
        WebClientInstallation restored = Assert.IsType<WebClientInstallation>(result.WebClient);
        Assert.Equal(client.InstallationId, restored.InstallationId);
        Assert.True(File.Exists(sentinel));
        AssertSucceeded(await InstallerOperations.RemoveClientAsync(new(Guid.NewGuid(), restored, false), updater, cancellationToken: cancellationToken).ConfigureAwait(true));
        Assert.False(File.Exists(sentinel));
        Assert.Empty(Directory.GetFiles(entries, "*.desktop"));
    }

    /// <summary>失敗した操作と段階を試験結果に残します。</summary>
    private static void AssertSucceeded(SetupResult result) => Assert.True(result.Outcome == EOutcome.Succeeded, $"{result.OperationId} {result.Stage} {result.Detail}");

    /// <summary>ループバックの空きポート番号を取得します。</summary>
    /// <returns>割り当てられた番号です。</returns>
    private static int FreePort(SocketType type, ProtocolType protocol)
    {
        using Socket socket = new(AddressFamily.InterNetwork, type, protocol);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
