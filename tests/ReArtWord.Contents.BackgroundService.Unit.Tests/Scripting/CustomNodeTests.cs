using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Control.Subworkflows;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Database;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scripting;

/// <summary>複数ファイルで構成する定義の保存形式から、配置ごとの実ワーカーへの引き渡しまでを確認します。</summary>
public sealed class CustomNodeTests
{
    /// <summary>入口が同じでも補助ファイルが欠けていれば、成功した解析を使い回しません。</summary>
    /// <returns>入口と補助ファイルそれぞれの診断です。</returns>
    [Fact]
    public async Task MissingAndBrokenCSharpFilesAreLocatedAsync()
        => await CheckInvalidFilesAsync("csharp", "static class Helper {\n    static void Broken( { }").ConfigureAwait(true);

    /// <summary>相対 import の参照切れと補助ファイルの構文エラーを実行前に区別します。</summary>
    /// <returns>入口と補助ファイルそれぞれの診断です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_PYTHON")]
    public async Task MissingAndBrokenPythonFilesAreLocatedAsync()
        => await CheckInvalidFilesAsync("python", "def apply(n):\n    return (").ConfigureAwait(true);

    /// <summary>相対 import と参照先の構文を、モジュールを評価せずに検証します。</summary>
    /// <returns>入口と補助ファイルそれぞれの診断です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_NODE")]
    public async Task MissingAndBrokenJavaScriptFilesAreLocatedAsync()
        => await CheckInvalidFilesAsync("javascript", "export function apply(n) {\n    const a = ;\n}").ConfigureAwait(true);

    /// <summary>ファイルの削除と構文エラーを正常な解析の前後に挟み、誤ったキャッシュの再利用を検出します。</summary>
    /// <returns>三通りのファイル構成と復元後の照合です。</returns>
    private static async Task CheckInvalidFilesAsync(string language, string invalid, CancellationToken cancellationToken = default)
    {
        ScriptAnalysisRequest valid = Request(language);
        ScriptAnalysis original = await ScriptAnalysisService.AnalyzeAsync(valid, cancellationToken).ConfigureAwait(true);
        Assert.NotNull(original.Contract);
        ScriptAnalysisRequest missing = valid with { Files = new Dictionary<string, string>(StringComparer.Ordinal) };
        ScriptAnalysis first = await ScriptAnalysisService.AnalyzeAsync(missing, cancellationToken).ConfigureAwait(true);
        Assert.Null(first.Contract);
        Assert.NotEqual(original.Fingerprint, first.Fingerprint);
        Assert.Contains(first.Diagnostics, message => message.Contains(ScriptFiles.Entry(language), StringComparison.Ordinal));
        string file = Assert.Single(valid.Files!).Key;
        ScriptAnalysisRequest broken = valid with { Files = new Dictionary<string, string>(StringComparer.Ordinal) { [file] = invalid } };
        ScriptAnalysis second = await ScriptAnalysisService.AnalyzeAsync(broken, cancellationToken).ConfigureAwait(true);
        Assert.Null(second.Contract);
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Contains(second.Diagnostics, message => message.Contains(file, StringComparison.Ordinal) && message.Contains('2', StringComparison.Ordinal));
        ScriptAnalysis restored = await ScriptAnalysisService.AnalyzeAsync(valid, cancellationToken).ConfigureAwait(true);
        Assert.NotNull(restored.Contract);
        Assert.Equal(original.Fingerprint, restored.Fingerprint);
    }

    /// <summary>入口と補助ファイルの型、既定値、別々の配置での上書きを確認します。</summary>
    /// <returns>C# のコンパイルと実行です。</returns>
    [Fact]
    public async Task CSharpHelpersAreCompiledWithTheEntryAsync() => await CheckAsync(Request("csharp")).ConfigureAwait(true);

    /// <summary>分離モードで同じ版の Python パッケージだけを相対参照します。</summary>
    /// <returns>Python の検証です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_PYTHON")]
    public async Task PythonRelativeImportRunsInIsolatedHostAsync() => await CheckAsync(Request("python")).ConfigureAwait(true);

    /// <summary>補助モジュールを相対参照する ES Module を実行します。</summary>
    /// <returns>Node.js の検証です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_NODE")]
    public async Task JavaScriptModuleRunsInIsolatedHostAsync() => await CheckAsync(Request("javascript")).ConfigureAwait(true);

    /// <summary>仮想ファイルを別の場所や別のファイルとして解釈できないことを確認します。</summary>
    [Theory]
    [InlineData("../helper.cs")]
    [InlineData("/helper.cs")]
    [InlineData("a\\helper.cs")]
    [InlineData("a//helper.cs")]
    [InlineData("COM1.cs")]
    [InlineData("main.cs")]
    [InlineData("helper.py")]
    [InlineData("a:b.cs")]
    public void RejectsAliasesAndPathsOutsideProject(string path)
    {
        Assert.False(ScriptFiles.Valid(new("csharp", "code", Files: new Dictionary<string, string>(StringComparer.Ordinal) { [path] = "code" })));
    }

    /// <summary>接続専用の設定は画面を介さない定数入力でも有効です。</summary>
    /// <returns>配置と定義の不整合を確認します。</returns>
    [Fact]
    public async Task ConnectionOnlyRejectsConstantsAndAnOldPlanKeepsItsOwnSourcesAsync()
    {
        ScriptAnalysisRequest request = Request("csharp");
        CustomNodeProject project = new(request, "Lighting", ["level"], await ScriptAnalysisService.AnalyzeAsync(request));
        WorkflowFixture fixture = Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        WorkflowDefinition definition = project.Document("light", "Level");
        await fixture.Sources.ApplyAsync(SubworkflowTests.Compile(fixture, definition));
        NodeDescriptor descriptor = Assert.Single(fixture.Registry.Descriptors, item => CustomNodeProject.IsCall(item.Type));
        Assert.Equal("Lighting", descriptor.Category);
        Assert.True(descriptor.Inputs[0].ConnectionOnly);
        Assert.False(descriptor.Inputs[1].ConnectionOnly);
        WorkflowDefinition parent = new("parent", "Parent", [Call("test", 2)], []);
        Assert.Null(fixture.Compiler.Compile(parent).Workflow);
        CustomNodeProject editable = project with { ConnectionOnly = [] };
        await fixture.Sources.ApplyAsync(SubworkflowTests.Compile(fixture, editable.Document("light", "Level")));
        CompiledWorkflow old = SubworkflowTests.Compile(fixture, parent);
        ScriptAnalysisRequest changed = request with { Files = new Dictionary<string, string>(StringComparer.Ordinal) { ["Logic/Scale.cs"] = "static class Scale { public static int Apply(int n) => n + 10; }" } };
        CustomNodeProject next = editable with { Source = changed };
        Assert.Null(fixture.Compiler.Compile(next.Document("light", "Level")).Workflow);
        next = next with { Analysis = await ScriptAnalysisService.AnalyzeAsync(changed) };
        await fixture.Sources.ApplyAsync(SubworkflowTests.Compile(fixture, next.Document("light", "Level")));
        Assert.Equal(6, await ValueAsync(fixture, old));
        Assert.Equal(16, await ValueAsync(fixture, SubworkflowTests.Compile(fixture, parent)));
    }

    /// <summary>用意したスクリプトを JSON 経由で別の定義に戻してから実行します。</summary>
    /// <returns>二つの配置の結果です。</returns>
    private static async Task CheckAsync(ScriptAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ScriptAnalysis analysis = await ScriptAnalysisService.AnalyzeAsync(request, cancellationToken).ConfigureAwait(true);
        Assert.Empty(analysis.Diagnostics);
        Assert.NotNull(analysis.Contract);
        CustomNodeProject project = new(request, "Lighting", [], analysis);
        WorkflowDefinition definition = ContractJson.Copy(project.Document("light", "Level"));
        WorkflowFixture fixture = Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.Sources.ApplyAsync(SubworkflowTests.Compile(fixture, definition), cancellationToken: cancellationToken).ConfigureAwait(true);
        WorkflowDefinition parent = new("parent", "Parent", [Call("one", null), Call("two", 4)], []);
        CompiledWorkflow plan = SubworkflowTests.Compile(fixture, parent);
        Assert.True(plan.OrderedNodes.All(item => ScriptSettings.IsScript(item.Type)));
        ExecutionReport report = await fixture.Engine.ExecuteAsync(plan, cancellationToken: cancellationToken).ConfigureAwait(true);
        Assert.True(report.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(report));
        Assert.Equal([3, 12], report.Nodes.OrderBy(item => item.NodeId, StringComparer.Ordinal).Select(node => Assert.Single(node.Targets).Result.Outputs["value"].Json.GetInt32()));
        ScriptAnalysis missing = await ScriptAnalysisService.AnalyzeAsync(request with { Files = new Dictionary<string, string>(StringComparer.Ordinal) }, cancellationToken).ConfigureAwait(true);
        Assert.Null(missing.Contract);
        Assert.NotEqual(analysis.Fingerprint, missing.Fingerprint);
    }

    /// <summary>実行版の違いを返却値で確認します。</summary>
    /// <returns>唯一のノードの整数値です。</returns>
    private static async Task<int> ValueAsync(WorkflowFixture fixture, CompiledWorkflow plan, CancellationToken cancellationToken = default)
    {
        ExecutionReport result = await fixture.Engine.ExecuteAsync(plan, cancellationToken: cancellationToken).ConfigureAwait(true);
        return Assert.Single(Assert.Single(result.Nodes).Targets).Result.Outputs["value"].Json.GetInt32();
    }

    /// <summary>スクリプトを実行する一つのテスト用 Peer を用意します。</summary>
    /// <returns>試験間でカタログを共有しない構成です。</returns>
    internal static WorkflowFixture Create()
    {
        string host = "Clutch-CS.CoreService";
        if (OperatingSystem.IsWindows())
        {
            host += ".exe";
        }
        WorkflowFixture fixture = new(ScriptingNodeRegistration.Create(new(Path.Combine(AppContext.BaseDirectory, host), [])).ToArray());
        fixture.Registry.Dynamic = new SubworkflowCatalog(fixture.Registry, fixture.Sources.GetEffectiveWorkflows);
        return fixture;
    }

    /// <summary>引数の既定値を持ち、別ファイルで最終値を計算するサンプルです。</summary>
    /// <returns>入口と補助ファイルです。</returns>
    internal static ScriptAnalysisRequest Request(string language)
    {
        Dictionary<string, string> files = new(StringComparer.Ordinal);
        switch (language)
        {
            case "python":
                files["Logic/scale.py"] = "def apply(n):\n    result = n\n    return result";
                return new(language, "from .Logic.scale import apply\ndef run(level: int, gain: int = 1) -> int:\n    n = level * gain\n    return apply(n)", PythonPath: Environment.GetEnvironmentVariable("CONTENTS_TEST_PYTHON"), Files: files);
            case "javascript":
                files["Logic/scale.mjs"] = "export function apply(n) {\n    const result = n;\n    return result;\n}";
                return new(language, "import { apply } from './Logic/scale.mjs';\nexport function run(level, gain = 1) {\n    const n = level * gain;\n    return apply(n);\n}", NodePath: Environment.GetEnvironmentVariable("CONTENTS_TEST_NODE"), Files: files);
            default:
                files["Logic/Scale.cs"] = "static class Scale { public static int Apply(int n) {\n    int result = n;\n    return result;\n} }";
                return new(language, "public static int Run(int level, int gain = 1)\n{\n    int n = level * gain;\n    return Scale.Apply(n);\n}", Files: files);
        }
    }

    /// <summary>同じコード定義への独立した配置を作ります。</summary>
    /// <returns>実行先と入力値を持つ呼び出しです。</returns>
    private static NodeDefinition Call(string id, int? gain)
    {
        Dictionary<string, NodeValue> inputs = new(StringComparer.Ordinal) { [ScriptInputPorts.Name("level")] = NodeValue.FromObject(3) };
        if (gain.HasValue)
        {
            inputs.Add(ScriptInputPorts.Name("gain"), NodeValue.FromObject(gain.Value));
        }
        return new(id, CustomNodeProject.CallType("light"), JsonSerializer.SerializeToElement(new { }), inputs, new(EExecutionScope.One, ["a"]));
    }
}
