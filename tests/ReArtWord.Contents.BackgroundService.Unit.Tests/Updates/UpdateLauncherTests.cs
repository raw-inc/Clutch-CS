using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Local;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Local;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>ランチャーをリンクで指定しても、試験で起動した実体以外は停止しません。</summary>
public sealed class UpdateLauncherTests
{
    /// <summary>直接指定、相対リンク、親ディレクトリを含む多段リンクを起動前に同じ実体へ固定します。</summary>
    [LinuxFact]
    public void ResolvesLauncherAndRejectsBrokenLinksBeforeStarting()
    {
        using MediaTestFiles files = new();
        using UpdateTestScope initial = new();
        using UpdateTestScope direct = new(initial.DotnetPath);
        string link = Path.Combine(files.Root, "dotnet");
        string parent = Path.Combine(files.Root, "sdk");
        Directory.CreateDirectory(Path.Combine(files.Root, "bin"));
        File.CreateSymbolicLink(Path.Combine(files.Root, "bin", "dotnet"), initial.DotnetPath);
        Directory.CreateSymbolicLink(parent, "bin");
        File.CreateSymbolicLink(link, Path.Combine("sdk", Path.GetFileName(initial.DotnetPath)));
        string chained = Path.Combine(files.Root, "current");
        File.CreateSymbolicLink(chained, "dotnet");
        using UpdateTestScope single = new(link);
        using UpdateTestScope multiple = new(chained);
        Assert.Equal(initial.DotnetPath, direct.DotnetPath);
        Assert.Equal(initial.DotnetPath, single.DotnetPath);
        Assert.Equal(initial.DotnetPath, multiple.DotnetPath);
        File.Delete(link);
        Assert.Throws<FileNotFoundException>(() => new UpdateTestScope(chained));
    }

    /// <summary>起動後にリンクが変わっても、元の dotnet で更新し、他の配置の DLL は停止しません。</summary>
    /// <returns>実プロセスの所有確認、更新と別配置の稼働継続です。</returns>
    [LinuxFact]
    public async Task ChangingTheLinkCannotRedirectTheUpdateOrStopAnotherApplicationAsync()
    {
        using MediaTestFiles files = new();
        using UpdateTestScope other = new();
        (ReleaseManifest Manifest, string Root) separate = await other.PackageAsync("v1", true).ConfigureAwait(true);
        (Guid separateInstance, ProcessIdentity unrelated) = await other.StartOriginalAsync(separate.Manifest, separate.Root).ConfigureAwait(true);
        string link = Path.Combine(files.Root, "dotnet");
        File.CreateSymbolicLink(link, other.DotnetPath);
        using UpdateTestScope scope = new(link);
        (ReleaseManifest Manifest, string Root) original = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        (Guid instance, ProcessIdentity owner) = await scope.StartOriginalAsync(original.Manifest, original.Root).ConfigureAwait(true);
        File.Delete(link);
        File.CreateSymbolicLink(link, "missing-launcher");
        (ReleaseManifest Manifest, string Root) update = await scope.PackageAsync("v2", true).ConfigureAwait(true);
        LocalUpdateJob job = scope.Job(update.Manifest, update.Root, instance, owner);
        Assert.Equal(other.DotnetPath, job.LauncherExecutablePath);
        Assert.True(await UpdateProcessControl.OwnsAsync(job, owner).ConfigureAwait(true));
        Assert.False(await UpdateProcessControl.OwnsAsync(job, unrelated).ConfigureAwait(true));
        Assert.False(await UpdateProcessControl.OwnsAsync(job with { LauncherArguments = ["exec"] }, owner).ConfigureAwait(true));
        Assert.Equal(EOutcome.Unknown, await UpdateProcessControl.StopAsync(job, unrelated).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true)).Outcome);
        Assert.Equal("v2", (await scope.HealthAsync().ConfigureAwait(true)).GetProperty("buildVersion").GetString());
        Assert.True(ProcessOs.IsRunning(unrelated));
        Assert.Equal(separateInstance, (await other.HealthAsync().ConfigureAwait(true)).GetProperty("instanceId").GetGuid());
    }
}
