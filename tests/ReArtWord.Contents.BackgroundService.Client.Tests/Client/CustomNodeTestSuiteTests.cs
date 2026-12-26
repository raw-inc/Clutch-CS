using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Values;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>コードの版と入力・期待値が一致する場合だけ、保存済みの結果を現在の判定に含めます。</summary>
public sealed class CustomNodeTestSuiteTests
{
    private static ScriptContract Contract => new(new Dictionary<string, ValueTypeDefinition>(StringComparer.Ordinal)
    {
        ["value"] = new("number"),
        ["scale"] = new("number", Optional: true),
    }, new("number"));

    private static ScriptAnalysisRequest Source => new("csharp", "Run", Files: new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Logic/Scale.cs"] = "Scale",
    });

    /// <summary>全件実行では異なる入力を一回ずつ送り、不一致の次の行も検証します。</summary>
    /// <returns>ケースごとの判定、対象 Peer と直近の実測値の復元です。</returns>
    [Fact]
    public async Task RunAllAndRestoreOnlyMatchingScopeAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite tests = await LoadAsync(browser);
        await tests.EditAsync(Case(1, "3"));
        await tests.EditAsync(Case(2, "4"));
        await tests.EditAsync(Case(-1, string.Empty) with { Throws = true, ExceptionType = "ArgumentException" });
        List<int> calls = [];
        await tests.RunAsync(Contract, "lab", null, (inputs, _) =>
        {
            int value = Assert.Single(inputs).Value.Json.GetInt32();
            calls.Add(value);
            return Task.FromResult(value < 0 ? Thrown("System.ArgumentException")
                                             : Success(value * 2));
        }, () => _ = tests.Active);

        Assert.Equal([1, 2, -1], calls);
        CustomNodeTestSuite restored = await LoadAsync(browser);
        Assert.Equal(["custom.failed", "custom.passed", "custom.passed"], restored.Cases.Select(restored.Status));
        Assert.Equal("2", restored.Cases[0].Result!.Actual);
        Assert.Equal("lab", restored.Cases[1].Result!.Peer);
        Assert.Equal("System.ArgumentException: gain", restored.Cases[2].Result!.Actual);
        Assert.Empty((await LoadAsync(browser, cluster: "other")).Cases);
        Assert.Empty((await LoadAsync(browser, id: "other")).Cases);
    }

    /// <summary>補助ファイルの編集や削除も検知し、元のコードに戻ると実測値を再利用できます。</summary>
    /// <returns>再読込、期待値の変更、一件だけの再テストと削除の検証です。</returns>
    [Fact]
    public async Task KeepPreviousValuesWhenSourceOrConditionsChangeAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite tests = await LoadAsync(browser);
        await tests.EditAsync(Case(2, "4"));
        await tests.EditAsync(Case(3, "4"));
        await tests.RunAsync(Contract, "lab", null, (_, _) => Task.FromResult(Success(4)), () => _ = tests.Active);
        tests = await LoadAsync(browser);
        CustomNodeTestCase first = tests.Cases[0];
        Assert.False(tests.HasChanges);
        tests.Observe(Source with { Code = "edited" });
        Assert.True(tests.HasChanges);
        tests.Observe(Source with { Files = new Dictionary<string, string>(StringComparer.Ordinal) { ["Logic/Scale.cs"] = "Edited" } });
        Assert.Equal("custom.sourceChanged", tests.Status(first));
        Assert.Equal("4", first.Result!.Actual);
        tests.Observe(Source with { Files = new Dictionary<string, string>(StringComparer.Ordinal) });
        Assert.True(tests.HasChanges);
        tests.Observe(Source);
        Assert.Equal("custom.passed", tests.Status(first));
        await tests.EditAsync(first.WithInput("value", "12"));
        Assert.Equal("custom.caseChanged", tests.Status(tests.Cases[0]));
        await tests.EditAsync(first with { Expected = "5" });
        Assert.Equal("custom.caseChanged", tests.Status(tests.Cases[0]));
        await tests.RunAsync(Contract, "another", first.Id, (_, _) => Task.FromResult(Success(5)), () => _ = tests.Active);
        Assert.Equal("another", tests.Cases[0].Result!.Peer);
        Assert.Equal("lab", tests.Cases[1].Result!.Peer);
        await tests.EditAsync(tests.Cases[1], remove: true);
        Assert.Equal("5", Assert.Single((await LoadAsync(browser)).Cases).Result!.Actual);
    }

    /// <summary>型名を省略すると入口からの例外だけが一致します。時限や通信障害は型名にかかわらず別扱いです。</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("ValueError", true)]
    [InlineData("Error", false)]
    [InlineData("valueerror", false)]
    public void MatchOnlyThrownExceptions(string type, bool match)
    {
        CustomNodeTestCase item = Case(0, "") with { Throws = true, ExceptionType = type };
        Assert.Equal(match, CustomNodeTestValues.Compare(item, null, Thrown("ValueError"), "a", "b").Matched);
        Assert.False(CustomNodeTestValues.Compare(item, null, Success(1), "a", "b").Matched);
        Assert.Null(CustomNodeTestValues.Compare(item, null, Thrown("ValueError") with { ExceptionType = null }, "a", "b").Matched);
        ScriptTrialState uncertain = new(Guid.NewGuid(), null, NodeResult.Failure("script.operationUnconfirmed", "ValueError", EOutcome.Unknown));
        Assert.Null(CustomNodeTestValues.Compare(item, null, uncertain, "a", "b").Matched);
    }

    /// <summary>JSON の構造、実バイト列、表示上限より後ろの差を比較します。</summary>
    [Fact]
    public void CompareStructuredAndBinaryResultsWithoutDisplayTruncation()
    {
        NodeValue expected = NodeValue.FromObject(new { a = 1, b = (int[])[2, 3] });
        Assert.True(CustomNodeTestValues.Equal(NodeValue.FromJson(JsonSerializer.Deserialize<JsonElement>("""{"b":[2,3],"a":1.0}""")), expected));
        Assert.False(CustomNodeTestValues.Equal(NodeValue.FromObject(new { a = 1, b = (int[])[3, 2] }), expected));
        Assert.False(CustomNodeTestValues.Equal(NodeValue.FromBytes(new byte[] { 1 }), NodeValue.FromBytes(new byte[] { 2 })));
        Assert.False(CustomNodeTestValues.Equal(NodeValue.FromBytes(Array.Empty<byte>()), NodeValue.Null));
        string prefix = new('x', 520);
        CustomNodeTestResult result = CustomNodeTestValues.Compare(Case(0, ""), NodeValue.FromObject(prefix + "1"), Success(prefix + "2"), "a", "b");
        Assert.False(result.Matched);
        Assert.Contains(prefix + "2", result.Actual, StringComparison.Ordinal);
    }

    /// <summary>入力ミスでは処理を開始せず、結果不明の処理を再送したり次へ進めたりしません。</summary>
    /// <returns>実行先への要求数と保存した実測値です。</returns>
    [Fact]
    public async Task InvalidInputAndInterruptedTrialsDoNotRepeatEffectsAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite tests = await LoadAsync(browser);
        CustomNodeTestCase first = Case(1, "invalid");
        await tests.EditAsync(first);
        await tests.EditAsync(Case(2, "2"));
        int calls = 0;
        await tests.RunAsync(Contract, "lab", null, (_, _) => Task.FromResult(Success(++calls)), () => _ = tests.Active);
        Assert.Equal(0, calls);
        Assert.Equal("custom.testInvalid", tests.Status(first));
        await tests.EditAsync(first with { Expected = "1" });
        await Assert.ThrowsAsync<HttpRequestException>(() => tests.RunAsync(Contract, "lab", null, (_, _) =>
        {
            calls++;
            throw new HttpRequestException();
        }, () => _ = tests.Active));

        Assert.Equal(1, calls);
        CustomNodeTestSuite restored = await LoadAsync(browser);
        Assert.Equal("custom.noVerdict", restored.Status(restored.Cases[0]));
        Assert.Equal("custom.notTested", restored.Status(restored.Cases[1]));
    }

    /// <summary>停止を受けた場合は、実行中のケースだけが結果不明になり、残りには触れません。</summary>
    /// <returns>新しい操作を要求しなかったことと、再読込後の状態です。</returns>
    [Fact]
    public async Task StopLeavesFollowingCasesUnstartedAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite tests = await LoadAsync(browser);
        await tests.EditAsync(Case(2, "4"));
        await tests.EditAsync(Case(3, "6"));
        int calls = 0;
        await tests.RunAsync(Contract, "lab", null, (_, _) =>
        {
            tests.Stop();
            calls++;
            return Task.FromResult(new ScriptTrialState(Guid.NewGuid(), null, NodeResult.Failure("cancelled", "stop", EOutcome.Cancelled)));
        }, () => _ = tests.Active);

        Assert.Equal(1, calls);
        CustomNodeTestSuite restored = await LoadAsync(browser);
        Assert.Equal("custom.noVerdict", restored.Status(restored.Cases[0]));
        Assert.Equal("custom.notTested", restored.Status(restored.Cases[1]));
    }

    /// <summary>別タブの壊れた値や未確認のデータを、空のケースで置き換えません。</summary>
    /// <returns>読み込みに失敗したデータの保全です。</returns>
    [Fact]
    public async Task InvalidSavedCasesCannotBeOverwrittenOnOpenAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite tests = await LoadAsync(browser);
        await tests.EditAsync(Case(2, "4"));
        string key = Assert.Single(browser.Local).Key;
        browser.Local[key] = "[null]";
        CustomNodeTestSuite broken = await LoadAsync(browser);
        Assert.False(broken.CanEdit);
        await broken.EditAsync(Case(3, "6"));
        Assert.Equal("[null]", browser.Local[key]);
    }

    /// <summary>同じ定義を別タブで編集しても、先に保存した値を黙って失いません。</summary>
    /// <returns>保存の競合と障害時の復旧です。</returns>
    [Fact]
    public async Task ConcurrentEditorsAndFailedWritesPreserveTheStoredCasesAsync()
    {
        BrowserTestRuntime browser = new();
        CustomNodeTestSuite first = await LoadAsync(browser);
        CustomNodeTestSuite second = await LoadAsync(browser);
        await first.EditAsync(Case(1, "3"));
        await second.EditAsync(Case(2, "4"));
        Assert.Equal("custom.testConflict", second.StorageProblem);
        await second.LoadAsync();
        Assert.Equal("3", Assert.Single(second.Cases).Expected);
        browser.FailWrites = true;
        await second.EditAsync(Case(5, "8"));
        Assert.Equal("custom.testWriteFailed", second.StorageProblem);
        browser.FailWrites = false;
        await second.SaveAsync();
        Assert.Equal(2, (await LoadAsync(browser)).Cases.Count);
    }

    /// <summary>実行していないテスト入力を作ります。</summary>
    /// <returns>省略可能な係数を指定していないケースです。</returns>
    private static CustomNodeTestCase Case(int input, string expected)
        => new(Guid.NewGuid(), new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = input.ToString(System.Globalization.CultureInfo.InvariantCulture) }, Expected: expected);

    /// <summary>正常な戻り値を作ります。</summary>
    /// <returns>試験完了応答です。</returns>
    private static ScriptTrialState Success<T>(T value) => new(Guid.NewGuid(), null, NodeResult.Success(NodeValue.FromObject(value)));

    /// <summary>関数で発生した例外の報告を作ります。</summary>
    /// <returns>型と表示メッセージの両方を含む応答です。</returns>
    private static ScriptTrialState Thrown(string type) => new(Guid.NewGuid(), null, NodeResult.Failure("script.executionFailed", type + ": gain"), type);

    /// <summary>同じブラウザーの保存先からケースを復元します。</summary>
    /// <returns>指定された Cluster と定義のテストです。</returns>
    private static async Task<CustomNodeTestSuite> LoadAsync(BrowserTestRuntime browser, string cluster = "gallery", string id = "test", CancellationToken cancellationToken = default)
    {
        CustomNodeTestSuite suite = new(new(browser), cluster, id);
        suite.Observe(Source);
        await suite.LoadAsync(cancellationToken).ConfigureAwait(true);
        return suite;
    }
}
