using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Releases;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>Core と ClientHost の更新先が dpkg の配布元と重ならないことを確認します。</summary>
public sealed class DebianPackageOwnershipTests
{
    /// <summary>実ファイルの配置や停止を始める前に、入れ替え先と一時領域を検証します。</summary>
    [Fact]
    public void UpdatersRejectTheKitButAllowIndependentInstallations()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        Guid id = Guid.NewGuid();
        string root = Path.Combine(Path.GetTempPath(), id.ToString("N"));
        UpdatesOptions options = new(Path.Combine(root, "core"), Path.Combine(root, "staging"), Path.Combine(root, "backups"),
            InterfaceId: "lo", LocalAddress: "127.0.0.1", ClusterId: "studio", BroadcastAddress: "127.255.255.255", ManagementPort: 47740);
        ReleaseManifest release = new("fixture", "linux-x64", "Clutch-CS.ClientHost", [], []);
        ClientUpdateJob job = new(id, release, Path.Combine(root, "client"), Path.Combine(root, "state"), new Uri("http://127.0.0.1:5081"), new(1, DateTimeOffset.UtcNow));
        Assert.Equal(options.InstallationRoot, new UpdateLayout(options, id).InstallationRoot);
        Assert.Equal(job.InstallationRoot, new ClientUpdateFiles(job).Installation);
        foreach (string path in new[] { "/usr/lib", "/usr/lib/clutch-cs", "/usr/lib/clutch-cs/cli/../core" })
        {
            Assert.Throws<InvalidDataException>(() => new UpdateLayout(options with { InstallationRoot = path }, id));
            Assert.Throws<InvalidDataException>(() => new ClientUpdateFiles(job with { InstallationRoot = path }));
        }
        string kit = "/usr/lib/clutch-cs/client";
        Assert.Throws<InvalidDataException>(() => new UpdateLayout(options with { StagingRoot = kit }, id));
        Assert.Throws<InvalidDataException>(() => new UpdateLayout(options with { BackupRoot = kit }, id));
        Assert.Throws<InvalidDataException>(() => new ClientUpdateFiles(job with { StateDirectory = kit }));
    }
}
