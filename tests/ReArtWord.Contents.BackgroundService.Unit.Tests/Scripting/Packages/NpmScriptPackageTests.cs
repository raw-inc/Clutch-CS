using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting.Packages;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting.Packages;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Data;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Database;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scripting.Packages;

/// <summary>実npmの導入と、ESM・CommonJS・固定構成を使うNode.js実行を検査します。</summary>
public sealed class NpmScriptPackageTests
{
    /// <summary>scoped・subpath・推移依存を扱い、更新・削除後も保存済みの環境で実行します。</summary>
    /// <returns>実HTTP・npm CLI・Node.jsワーカーによる確認です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_NODE")]
    public async Task NpmImportsKeepTheirSavedDependencyGraphAsync()
    {
        NpmRegistryFixture registry = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable registryLifetime = registry.ConfigureAwait(true);
        ScriptPackageFixture fixture = new(registry.Address);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ScriptPackageOperation installed = await fixture.ChangeAsync(EScriptPackageKind.Npm, "1.0.0").ConfigureAwait(true);
        Assert.True(installed.Outcome == EOutcome.Succeeded, installed.Reason);
        ScriptPackageEnvironmentInfo current = fixture.Store.Current(EScriptPackageKind.Npm)!;
        Assert.Equal(2, current.Installed.Count);
        Assert.Equal(NodePackageRuntime.NodePath(), current.NodePath);
        if (NodePackageRuntime.NpmPath is { } specified)
        {
            Assert.Equal(specified, current.NpmPath);
        }
        string code = "import { read } from '@contents/entry'; import suffix from '@contents/entry/extra'; export async function run() { return read() + suffix; }";
        JsonElement manual = JsonSerializer.SerializeToElement(new { arguments = new { }, result = new { type = "string" } });
        string first = await fixture.SettingsAsync("javascript", code, manual).ConfigureAwait(true);
        Assert.Equal("first!", (await fixture.ExecuteSuccessfullyAsync("javascript", first).ConfigureAwait(true)).Outputs["value"].GetString());
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAsync(EScriptPackageKind.Npm, "2.0.0").ConfigureAwait(true)).Outcome);
        string second = await fixture.SettingsAsync("javascript", code, manual).ConfigureAwait(true);
        Assert.Equal("second!", (await fixture.ExecuteSuccessfullyAsync("javascript", second).ConfigureAwait(true)).Outputs["value"].GetString());
        Assert.Equal("first!", (await fixture.ExecuteSuccessfullyAsync("javascript", first).ConfigureAwait(true)).Outputs["value"].GetString());
        string revision = fixture.Store.Current(EScriptPackageKind.Npm)!.Revision;
        ScriptPackageOperation failed = await fixture.ChangeAsync(EScriptPackageKind.Npm, "99.0.0").ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, failed.Outcome);
        Assert.Equal("script.packages.npmResolveFailed", failed.Reason);
        Assert.Equal(revision, fixture.Store.Current(EScriptPackageKind.Npm)!.Revision);
        Assert.Equal(installed, fixture.Manager.Change(installed.Request));
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAsync(EScriptPackageKind.Npm, "2.0.0", remove: true).ConfigureAwait(true)).Outcome);
        Assert.Empty(fixture.Store.Current(EScriptPackageKind.Npm)!.Requested);
        Assert.Equal("second!", (await fixture.ExecuteSuccessfullyAsync("javascript", second).ConfigureAwait(true)).Outputs["value"].GetString());
        string missing = await fixture.SettingsAsync("javascript", code, manual).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, (await fixture.Node("javascript").ExecuteAsync(NodeTestContext.Create(missing)).ConfigureAwait(true)).Outcome);
        string outside = Path.Combine(fixture.DirectoryPath, "node_modules", "outside-package");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "package.json"), "{\"name\":\"outside-package\",\"version\":\"1.0.0\",\"type\":\"module\",\"main\":\"index.js\"}").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(outside, "index.js"), "export default 'must-not-load';").ConfigureAwait(true);
        string external = await fixture.SettingsAsync("javascript", "import value from 'outside-package'; export function run() { return value; }", manual).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, (await fixture.Node("javascript").ExecuteAsync(NodeTestContext.Create(external)).ConfigureAwait(true)).Outcome);
    }

    /// <summary>標準配置と明示指定の優先順位を保ち、存在しない指定を別の npm で代用しません。</summary>
    /// <returns>選択された CLI の絶対パスと、未導入時の理由コードです。</returns>
    [Theory]
    [InlineData("bin/node_modules/npm/bin/npm-cli.js")]
    [InlineData("lib/node_modules/npm/bin/npm-cli.js")]
    [InlineData("share/nodejs/npm/bin/npm-cli.js")]
    public async Task NpmUsesOnlyTheSpecifiedInstallationAsync(string layout)
    {
        ScriptPackageFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        string node = CreateFile(fixture.DirectoryPath, "bin/node");
        string alternative = CreateFile(fixture.DirectoryPath, "other/npm-cli.js");
        AssertMissingCli(node, null);
        string bundled = CreateFile(fixture.DirectoryPath, layout);
        Assert.Equal(bundled, NpmScriptPackages.FindCli(node, null));
        Assert.Equal(alternative, NpmScriptPackages.FindCli(node, alternative));
        File.Delete(alternative);
        AssertMissingCli(node, alternative);
    }

    /// <summary>多段リンクでは、指定側に npm がなければ最終リンク先の配布物を使います。</summary>
    /// <returns>別の配布物の混入とリンク切れ時の代替起動を防ぐ確認です。</returns>
    [LinuxFact]
    public async Task NpmFollowsTheSelectedNodeWithoutMixingInstallationsAsync()
    {
        ScriptPackageFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        string root = fixture.DirectoryPath;
        string runtime = CreateFile(root, "node24/bin/node");
        string bundled = CreateFile(root, "node24/lib/node_modules/npm/bin/npm-cli.js");
        string other = CreateFile(root, "node25/lib/node_modules/npm/bin/npm-cli.js");
        string bin = Directory.CreateDirectory(Path.Combine(root, "profile", "bin")).FullName;
        string link = Path.Combine(bin, "node");
        File.CreateSymbolicLink(Path.Combine(bin, "current"), "../../node24/bin/node");
        File.CreateSymbolicLink(link, "current");
        Assert.Equal(bundled, NpmScriptPackages.FindCli(link, null));
        Assert.Equal(other, NpmScriptPackages.FindCli(link, other));
        string local = CreateFile(bin, "node_modules/npm/bin/npm-cli.js");
        Assert.Equal(local, NpmScriptPackages.FindCli(link, null));
        File.Delete(local);
        string broken = Path.Combine(root, "missing-cli.js");
        File.CreateSymbolicLink(broken, "missing-target");
        AssertMissingCli(link, broken);
        File.Delete(runtime);
        AssertMissingCli(link, null);
    }

    /// <summary>試験用ディレクトリ内に、探索対象のファイルだけを用意します。</summary>
    /// <returns>OS の区切り文字に揃えた絶対パスです。</returns>
    private static string CreateFile(string root, string relative)
    {
        string path = Path.GetFullPath(relative, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    /// <summary>未導入の CLI と、パッケージの解決・導入に失敗した場合を区別します。</summary>
    private static void AssertMissingCli(string node, string? cli)
    {
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => NpmScriptPackages.FindCli(node, cli));
        Assert.Equal("script.packages.npmPathRequired", error.Message);
    }

    /// <summary>npmの別名・URL・範囲指定を固定版要求として誤って受理しません。</summary>
    /// <returns>副作用開始前の拒否です。</returns>
    [Fact]
    public async Task NpmRequiresRegistryNamesAndExactVersionsAsync()
    {
        ScriptPackageFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        foreach (string version in new[] { "latest", "^1.0.0", "~1.0.0", "file:archive.tgz", "npm:other@1.0.0", "1.0.0 --global" })
        {
            Assert.Throws<ArgumentException>(() => fixture.Manager.Change(new(Guid.NewGuid(), EScriptPackageKind.Npm, new("@scope/name", version))));
        }
        Assert.Throws<ArgumentException>(() => fixture.Manager.Change(new(Guid.NewGuid(), EScriptPackageKind.Npm, new("../../target", "1.0.0"))));
        ScriptPackageOperation missingRuntime = fixture.Manager.Change(new(Guid.NewGuid(), EScriptPackageKind.Npm, new("@scope/name", "1.0.0")));
        Assert.Equal(EOutcome.NotExecuted, missingRuntime.Outcome);
        Assert.Equal("script.packages.nodePathRequired", missingRuntime.Reason);
    }

    /// <summary>新しい省略可能項目で、保存済みC#・Pythonの解析指紋を変えません。</summary>
    [Fact]
    public void OldAnalysisRequestsKeepTheirFingerprints()
    {
        ScriptAnalysisRequest request = new("csharp", "public static int Run() => 1;");
        Assert.Equal(ContractJson.Hash(new { language = request.Language, code = request.Code, pythonPath = (string?)null }), ContractJson.Hash(request));
    }
}
