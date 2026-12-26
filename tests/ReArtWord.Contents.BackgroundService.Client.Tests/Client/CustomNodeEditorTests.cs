using System.Text.Json.Nodes;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Fields;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Catalog;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Values;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Documents;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>ファイルを別の領域に移しても、コードや停止位置が別ファイルに移らないことを確認します。</summary>
public sealed class CustomNodeEditorTests
{
    /// <summary>通常カタログとクイック追加で、利用者の分類が一つの最上位グループになります。</summary>
    [Fact]
    public void GroupCustomNodesByTheirOwnCategory()
    {
        ScriptAnalysisRequest source = new("csharp", "public static int Run() => 1;", Files: new Dictionary<string, string>(StringComparer.Ordinal));
        ScriptContract ports = new(new Dictionary<string, ValueTypeDefinition>(StringComparer.Ordinal), new("integer"));
        CustomNodeProject project = new(source, "Lighting", [], new(ContractJson.Hash(source), ports, []));
        NodeDescriptor first = project.Describe(project.Document("light", "Light"));
        NodeDescriptor second = project.Describe(project.Document("dimmer", "Dimmer"));
        NodeDescriptor other = first with { Category = "Audio", DisplayName = "Sound", Type = CustomNodeProject.CallType("sound") };
        NodeDescriptor[] catalog = [first, second, other];
        IReadOnlyList<CatalogGroup> groups = CatalogPresentation.Groups(catalog, ECatalogLayout.Category, item => item.DisplayName, "ja");
        Assert.Equal(2, groups.Count);
        CatalogGroup lighting = Assert.Single(groups, item => string.Equals(item.Category, "Lighting", StringComparison.Ordinal));
        Assert.Equal("Lighting", lighting.Label);
        Assert.Equal([second, first], lighting.Items);
        Assert.Equal(lighting.Items, NodeQuickSearch.Find(catalog, string.Empty, "Lighting", item => item.DisplayName, item => item.Description, "ja"));
        Assert.Empty(NodeQuickSearch.Find(catalog, string.Empty, "CustomNode / Lighting", item => item.DisplayName, item => item.Description, "ja"));
    }

    /// <summary>別の型を選び直しても構造化した引数と以前の草稿は書き換えません。</summary>
    [Fact]
    public void SelectingTypesPreservesNestedDefinitionsAndThePreviousDraft()
    {
        JsonNode original = JsonNode.Parse("""{"arguments":{"values":{"type":"array","elementType":{"type":"integer"}}}}""")!;
        JsonObject input = ScriptTypeChoices.Choose(original, "value", "number");
        JsonObject result = ScriptTypeChoices.Choose(input, null, "string");
        Assert.Equal("array", ScriptTypeChoices.Read(result, "values"));
        Assert.Equal("integer", result["arguments"]!["values"]!["elementType"]!["type"]!.GetValue<string>());
        Assert.Equal("number", ScriptTypeChoices.Read(result, "value"));
        Assert.Equal("string", ScriptTypeChoices.Read(result, null));
        Assert.Empty(ScriptTypeChoices.Read(original, "value"));
        Assert.Empty(ScriptTypeChoices.Read(input, null));
        Assert.Empty(ScriptTypeChoices.Read(ScriptTypeChoices.Choose(result, "value", null), "value"));
    }

    /// <summary>六分割、再配置、一画面への復帰では、同じファイルのタブを使い続けます。</summary>
    [Fact]
    public void DockAndRejoinKeepTabsAndBreakpoints()
    {
        CustomSourceTabs tabs = new();
        string[] paths = ["Main.cs", "A.cs", "B.cs", "C.cs", "D.cs", "E.cs", "F.cs"];
        tabs.Open(paths[0]);
        tabs.Open(paths[1]);
        CustomSourceTabs.Tab helper = tabs.Current!;
        helper.Points.Add(9);
        tabs.Split(6, paths);
        Assert.Equal(6, tabs.Opened.Select(tabs.Position).Distinct().Count());
        Assert.Same(helper, tabs.Current);
        tabs.Move(helper, 5);
        tabs.Open("F.cs");
        tabs.Split(1, paths);
        Assert.Equal(7, tabs.Opened.Count);
        Assert.Single(tabs.Opened, tab => tabs.Position(tab) == 0);
        tabs.Open("A.cs");
        Assert.Same(helper, tabs.Current);
        Assert.Equal(9, Assert.Single(tabs.Current!.Points));
        Assert.All(tabs.Opened.Where(tab => tab != helper), tab => Assert.Empty(tab.Points));
        tabs.Close(helper);
        Assert.NotNull(tabs.Current);
        Assert.DoesNotContain(helper, tabs.Opened);
    }

    /// <summary>公開せずに別の Cluster を開いても、利用者のコードだけを復元します。</summary>
    /// <returns>端末内の草稿を読み直した結果です。</returns>
    [Theory]
    [InlineData("csharp", "Main.cs", "Logic/Scale.cs")]
    [InlineData("python", "main.py", "logic/scale.py")]
    [InlineData("javascript", "main.mjs", "logic/scale.mjs")]
    public async Task RestoreLocalDraftWithoutTrialDataAsync(string language, string entry, string helper)
    {
        using HttpClient http = new();
        EditorDocument model = new(new(new BrowserTestRuntime()));
        await model.SwitchTargetAsync("gallery", "peer").ConfigureAwait(true);
        WorkflowDefinition document = CustomNodeTemplates.Create("照明", "Lighting", language);
        model.Import(document);
        CustomNodeEditorSession session = new(model, new ManagementApi(http));
        session.Sync();
        Assert.Equal([entry, helper], session.Paths);
        session.Tabs.Open(helper);
        session.Tabs.Current!.Points.Add(2);
        string original = session.Code(entry);
        string changed = session.Code(helper) + "\n";
        session.Edit(helper, changed);
        Assert.False(session.FileChange(helper, "../" + helper));
        Assert.False(session.FileChange(helper, entry));
        Assert.Equal(original, session.Code(entry));
        await model.PersistAsync().ConfigureAwait(true);
        await model.SwitchTargetAsync("other", "peer").ConfigureAwait(true);
        await model.SwitchTargetAsync("gallery", "peer").ConfigureAwait(true);
        Assert.True(await model.TryOpenDraftAsync(document.Id).ConfigureAwait(true));
        CustomNodeEditorSession restored = new(model, new ManagementApi(http));
        restored.Sync();
        Assert.Equal(changed, restored.Code(helper));
        Assert.Equal("Lighting", restored.Project.Category);
        Assert.Equal(language, restored.Project.Source.Language);
        restored.Tabs.Open(helper);
        Assert.Empty(restored.Tabs.Current!.Points);
        Assert.True(model.Draft.Document.IsCustomNode);
        Assert.Null(model.Draft.BaseRevision);
    }

    /// <summary>サイズ超過を前回の有効な入力で代替せず、修正できる状態で保持します。</summary>
    /// <returns>上限超過と再入力後の状態です。</returns>
    [Fact]
    public async Task OversizeEditBlocksSaveUntilCorrectedAsync()
    {
        using HttpClient http = new();
        EditorDocument model = new(new(new BrowserTestRuntime()));
        await model.SwitchTargetAsync("gallery", "peer").ConfigureAwait(true);
        model.Import(CustomNodeTemplates.Create("Sample", "Lighting", "csharp"));
        CustomNodeEditorSession session = new(model, new ManagementApi(http));
        session.Sync();
        string text = new('a', 65537);
        session.Edit("Main.cs", text);
        Assert.True(model.HasInvalidInputs);
        Assert.Equal(text, session.Code("Main.cs"));
        session.Edit("Main.cs", "public static int Run() => 1;");
        Assert.False(model.HasInvalidInputs);
        Assert.Equal(session.Code("Main.cs"), CustomNodeProject.Read(model.Draft.Document).Source.Code);
    }
}
