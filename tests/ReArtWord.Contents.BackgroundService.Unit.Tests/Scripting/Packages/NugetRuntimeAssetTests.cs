using System.Runtime.InteropServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting.Packages;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting.Packages;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scripting.Packages;

/// <summary>対象RIDの限定、フォールバック、OS限定依存と版競合の境界を実NuGetで検証します。</summary>
public sealed class NugetRuntimeAssetTests
{
    /// <summary>フォールバックRIDを復元対象へ増やさず、現在OSのネイティブ資産だけを選択します。</summary>
    /// <returns>実ローカルフィードの復元結果です。</returns>
    [Fact(Skip = "旧仕様では net10.0 を復元対象としていました。現在の対象と RID の選択は Net11SelectsCompatibleLibrariesAndOnlyTheCurrentRuntimeAsync で検証します。")]
    public async Task RuntimeGraphSelectsFallbackAssetsWithoutRestoringOtherPlatformsAsync()
    {
        using NugetAssetFixture fixture = new();
        string runtime = RuntimeInformation.RuntimeIdentifier;
        string fallback = "unix";
        string other = "win-x64";
        if (OperatingSystem.IsWindows())
        {
            fallback = "win";
            other = "linux-x64";
        }
        fixture.Package("contents.test.fallback", "1.0.0", ["lib/net10.0/Fallback.dll", "runtimes/" + fallback + "/native/Fallback.bin", "runtimes/" + other + "/native/Other.bin"]);
        fixture.Package("contents.test.native", "1.0.0", ["lib/net10.0/Managed.dll", "runtimes/" + runtime + "/native/Exact.bin", "runtimes/" + other + "/native/Other.bin"], "contents.test.fallback", "[1.0.0]");
        ScriptPackageEnvironment environment = await fixture.RestoreAsync([new("contents.test.native", "1.0.0")]).ConfigureAwait(true);
        Assert.Equal(2, environment.NativeLibraries.Count);
        Assert.Contains(environment.NativeLibraries, path => string.Equals(File.ReadAllText(path), "runtimes/" + fallback + "/native/Fallback.bin", StringComparison.Ordinal));
        Assert.Contains(environment.NativeLibraries, path => string.Equals(File.ReadAllText(path), "runtimes/" + runtime + "/native/Exact.bin", StringComparison.Ordinal));
        using JsonDocument assets = fixture.Assets();
        Assert.Equal(["net10.0", "net10.0/" + runtime], assets.RootElement.GetProperty("targets").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>フォールバックRIDを復元対象へ増やさず、現在OSのネイティブ資産だけを選択します。</summary>
    /// <returns>実ローカルフィードの復元結果です。</returns>
    [Fact]
    public async Task Net11SelectsCompatibleLibrariesAndOnlyTheCurrentRuntimeAsync()
    {
        using NugetAssetFixture fixture = new();
        string runtime = RuntimeInformation.RuntimeIdentifier;
        string fallback = "unix";
        string other = "win-x64";
        if (OperatingSystem.IsWindows())
        {
            fallback = "win";
            other = "linux-x64";
        }
        fixture.Package("contents.test.fallback", "1.0.0", ["lib/net10.0/Fallback.dll", "runtimes/" + fallback + "/native/Fallback.bin", "runtimes/" + other + "/native/Other.bin"]);
        fixture.Package("contents.test.native", "1.0.0", ["lib/net10.0/Managed.dll", "runtimes/" + runtime + "/native/Exact.bin", "runtimes/" + other + "/native/Other.bin"], "contents.test.fallback", "[1.0.0]");
        ScriptPackageEnvironment environment = await fixture.RestoreAsync([new("contents.test.native", "1.0.0")]).ConfigureAwait(true);
        Assert.Equal(2, environment.Assemblies.Count);
        Assert.Equal(2, environment.NativeLibraries.Count);
        Assert.Contains(environment.NativeLibraries, path => string.Equals(File.ReadAllText(path), "runtimes/" + fallback + "/native/Fallback.bin", StringComparison.Ordinal));
        Assert.Contains(environment.NativeLibraries, path => string.Equals(File.ReadAllText(path), "runtimes/" + runtime + "/native/Exact.bin", StringComparison.Ordinal));
        using JsonDocument assets = fixture.Assets();
        Assert.Equal(["net11.0", "net11.0/" + runtime], assets.RootElement.GetProperty("targets").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>旧構成を固定したワークフローと、新たに復元する同じ版のパッケージを区別します。</summary>
    /// <returns>ローカルフィードの復元と、保存済み構成の再読込みです。</returns>
    [Fact]
    public async Task SameVersionSelectsNet11WithoutReplacingPinnedNet10Async()
    {
        using NugetAssetFixture fixture = new();
        string id = "contents.test.multi", version = "1.0.0";
        fixture.Package(id, version, ["lib/net10.0/Multi.dll", "lib/net11.0/Multi.dll"]);
        ScriptPackageReference[] packages = [new(id, version)];
        EScriptPackageKind kind = EScriptPackageKind.Nuget;
        string legacy = ContractJson.Hash(new { Kind = kind, Packages = packages, Installed = packages, PythonVersion = (string?)null });
        string oldLibrary = Path.Combine(fixture.DirectoryPath, "cache", id, version, "lib", "net10.0", "Multi.dll");
        ScriptPackageStore store = new(fixture.DirectoryPath);
        ScriptPackageEnvironment current = await fixture.RestoreAsync(packages).ConfigureAwait(true);
        store.Publish(new(new(kind, legacy, packages, packages, DateTimeOffset.UtcNow), [oldLibrary], [oldLibrary], []));
        Assert.Null(store.FindRequested(kind, packages, null, null));
        Assert.NotEqual(legacy, current.Info!.Revision);
        store.Publish(current);

        ScriptPackageStore reopened = new(fixture.DirectoryPath);
        ScriptPackageEnvironment selected = reopened.FindRequested(kind, packages, null, null)!;
        Assert.Equal(current.Info.Revision, selected.Info!.Revision);
        Assert.Equal("lib/net11.0/Multi.dll", await File.ReadAllTextAsync(Assert.Single(selected.Assemblies)).ConfigureAwait(true));
        Assert.Equal("lib/net11.0/Multi.dll", await File.ReadAllTextAsync(Assert.Single(selected.References)).ConfigureAwait(true));
        Assert.Equal("lib/net10.0/Multi.dll", await File.ReadAllTextAsync(Assert.Single(reopened.Resolve(kind, legacy).Assemblies)).ConfigureAwait(true));
    }

    /// <summary>.NET 11 専用パッケージも解析と実行の両方に使用できます。</summary>
    /// <returns>専用フィードから復元した参照の確認です。</returns>
    [Fact]
    public async Task Net11OnlyLibraryCanBeRestoredAsync()
    {
        using NugetAssetFixture fixture = new();
        fixture.Package("contents.test.only", "1.0.0", ["lib/net11.0/Only.dll"]);
        ScriptPackageEnvironment environment = await fixture.RestoreAsync([new("contents.test.only", "1.0.0")]).ConfigureAwait(true);
        Assert.Equal(Assert.Single(environment.References), Assert.Single(environment.Assemblies));
    }

    /// <summary>別OSでだけ呼び出す推移依存は参照を維持し、実行資産へ混入させません。</summary>
    /// <returns>PackageReferenceと同じOS限定依存の扱いです。</returns>
    [Fact]
    public async Task PlatformSpecificTransitiveDependencyPreservesCompileReferenceAsync()
    {
        using NugetAssetFixture fixture = new();
        string other = "win-x64";
        if (OperatingSystem.IsWindows())
        {
            other = "linux-x64";
        }
        fixture.Package("contents.test.platform", "1.0.0", ["ref/net10.0/Platform.dll", "runtimes/" + other + "/lib/net10.0/Platform.dll"]);
        fixture.Package("contents.test.entry", "1.0.0", ["lib/net10.0/Entry.dll"], "contents.test.platform", "[1.0.0]");
        ScriptPackageEnvironment environment = await fixture.RestoreAsync([new("contents.test.entry", "1.0.0")]).ConfigureAwait(true);
        Assert.Equal(2, environment.Info!.Installed.Count);
        Assert.Contains(environment.References, path => string.Equals(Path.GetFileName(path), "Platform.dll", StringComparison.Ordinal));
        Assert.DoesNotContain(environment.Assemblies, path => string.Equals(Path.GetFileName(path), "Platform.dll", StringComparison.Ordinal));
        Assert.Single(environment.Assemblies);
    }

    /// <summary>OS資産の検査方針を揃えても、推移依存のダウングレード・範囲外選択は失敗させます。</summary>
    /// <returns>NuGetが警告として返す版競合も拒否する確認です。</returns>
    [Theory]
    [InlineData("[2.0.0,)", "1.0.0", "NU1605")]
    [InlineData("[1.0.0]", "2.0.0", "NU1608")]
    public async Task VersionConflictsStillFailAsync(string range, string directVersion, string code)
    {
        using NugetAssetFixture fixture = new();
        fixture.Package("contents.test.dependency", "1.0.0", ["lib/net10.0/Dependency.dll"]);
        fixture.Package("contents.test.dependency", "2.0.0", ["lib/net10.0/Dependency.dll"]);
        fixture.Package("contents.test.entry", "1.0.0", ["lib/net10.0/Entry.dll"], "contents.test.dependency", range);
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.RestoreAsync([new("contents.test.entry", "1.0.0"), new("contents.test.dependency", directVersion)])).ConfigureAwait(true);
        Assert.Contains(code, failure.Message, StringComparison.Ordinal);
    }
}
