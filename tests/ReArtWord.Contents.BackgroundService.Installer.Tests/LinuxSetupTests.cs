using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Installer.Models;
using ReArtWord.Contents.BackgroundService.Installer.Services;
using ReArtWord.Contents.BackgroundService.Installer.ViewModels;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Installer.Tests;

/// <summary>Linux の推奨設定と管理者向け操作の境界を確認します。</summary>
public sealed class LinuxSetupTests
{
    /// <summary>推奨設定では直前のサービス選択を使い回しません。</summary>
    /// <returns>確認画面の設定と配置先の検証です。</returns>
    [Fact]
    public async Task RecommendedInstallationUsesOnlyUserDirectories()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using SetupFixture fixture = new();
        await fixture.InitializeAsync().ConfigureAwait(true);
        InstallationViewModel state = Create(fixture);
        state.Advanced = false;
        state.PerUser = false;
        state.Components.Install = false;
        await WizardExecution.PrepareAsync(state).ConfigureAwait(true);
        Assert.True(state.Settings().PerUser);
        Assert.Equal(InstallationPolicy.DefaultRoot(state.Cluster, true), state.Root);
        Assert.Equal(Path.Combine("/var/lib/Clutch-CS/Core", state.Cluster), InstallationPolicy.DefaultRoot(state.Cluster, false));
        Assert.Equal("/var/lib/Clutch-CS/Client", WebClientCatalog.DefaultRoot(false));
        Assert.NotEqual(WebClientCatalog.DefaultRoot(false), WebClientCatalog.DefaultRoot(true));
    }

    /// <summary>Core と Web クライアントのどちらが管理者権限を必要としても、最初の配置前に拒否します。</summary>
    /// <returns>確認時と実行時の二重チェックです。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SystemScopeIsRejectedBeforeEitherComponent(bool perUser, bool clientService)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using SetupFixture fixture = new();
        await fixture.InitializeAsync().ConfigureAwait(true);
        InstallationViewModel state = Create(fixture);
        state.PerUser = perUser;
        state.Components.RunAsService = clientService;
        InvalidDataException review = await Assert.ThrowsAsync<InvalidDataException>(() => WizardExecution.PrepareAsync(state)).ConfigureAwait(true);
        InvalidDataException execute = await Assert.ThrowsAsync<InvalidDataException>(() => WizardExecution.ExecuteAsync(state, new Progress<OperationProgress>())).ConfigureAwait(true);
        Assert.Equal(review.Message, execute.Message);
        Assert.False(Directory.Exists(state.Root));
        Assert.Throws<InvalidOperationException>(() => InstallerOperations.RequireLocalScope(false));
    }

    /// <summary>保存先の権限を制限し、リンク経由で別のディレクトリを変更しません。</summary>
    [Fact]
    public void PrivateDataRejectsSymbolicLinksAndSystemScopeOutsideSystemRoot()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using SetupFixture fixture = new();
        InstallationPlatform platform = new();
        string data = Path.Combine(fixture.Root, "private");
        platform.PrepareDirectory(data, true, true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(data));
        string link = Path.Combine(fixture.Root, "link");
        Directory.CreateSymbolicLink(link, data);
        Assert.Throws<UnauthorizedAccessException>(() => platform.PrepareDirectory(link, true, true));
        Assert.Throws<UnauthorizedAccessException>(() => platform.PrepareDirectory(fixture.Root, false));
        Assert.Throws<InvalidDataException>(() => platform.PrepareDirectory("/usr/lib/clutch-cs/core", true));
    }

    /// <summary>大文字と小文字が異なる別配置からコピーした記録では保守を始めません。</summary>
    /// <returns>Core とクライアントの所有記録の検証です。</returns>
    [Fact]
    public async Task DifferentCaseDoesNotIdentifyAnInstallationOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using SetupFixture fixture = new();
        await fixture.InitializeAsync().ConfigureAwait(true);
        string root = fixture.Settings.Root;
        string other = Path.Combine(fixture.Root, "Installed");
        Directory.CreateDirectory(other);
        Guid id = Guid.NewGuid();
        InstallationRecord core = new(id, fixture.Settings, "Clutch-CS-" + id.ToString("N"), "core", "updater", "client", DateTimeOffset.UtcNow);
        WebClientInstallation client = new(id, root, "client", 5081, true);
        await InstallationFiles.WriteAsync(Path.Combine(other, InstallationFiles.RecordName), core).ConfigureAwait(true);
        await InstallationFiles.WriteAsync(Path.Combine(other, WebClientCatalog.RecordName), client).ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallationFiles.ReadAsync(other)).ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => WebClientCatalog.ReadAsync(other, false)).ConfigureAwait(true);
    }

    /// <summary>再起動に対応しない環境では確認済みでも OS へ要求しません。</summary>
    /// <returns>完了画面からの要求回数です。</returns>
    [Fact]
    public async Task UnsupportedRestartDoesNotReachTheOperatingSystem()
    {
        TestInteraction interaction = new() { SupportsRestart = false };
        InstallationViewModel settings = new();
        WizardViewModel wizard = new(settings, new DiscoveryViewModel(settings), interaction) { Page = EWizardPage.Result, Installed = true, RestartConfirmed = true };
        Assert.False(wizard.SupportsRestart);
        Assert.Equal(wizard.Text["Finish"], wizard.NextLabel);
        await wizard.RestartCommand.ExecuteAsync(null).ConfigureAwait(true);
        Assert.Equal(0, interaction.RestartRequests);
    }

    /// <summary>既存の導入や設定と重ならない入力を作成します。</summary>
    /// <returns>新規導入の入力です。</returns>
    private static InstallationViewModel Create(SetupFixture fixture)
    {
        InstallationViewModel state = new()
        {
            Package = fixture.Settings.PackageRoot, Cluster = Guid.NewGuid().ToString("N"), NewCluster = true,
            Advanced = true, Accepted = true, LicenseRead = true, Root = fixture.Settings.Root,
        };

        state.Networks.Add(fixture.Settings.Network);
        state.Components.Install = true;
        return state;
    }
}
