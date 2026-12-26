using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting.Debugging;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Database;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scripting;

/// <summary>実際の子プロセスで、停止・ステップ操作が現在のテスト一回にだけ効くことを確認します。</summary>
public sealed class CustomNodeTrialTests
{
    /// <summary>反射のラッパーと利用者の内側の例外のどちらも期待型に使いません。</summary>
    /// <returns>同期・非同期の入口で実際に投げた型です。</returns>
    [Theory]
    [InlineData("public static int Run() => throw new System.ArgumentException(\"gain\", new System.Exception());")]
    [InlineData("public static async System.Threading.Tasks.Task<int> Run() { await System.Threading.Tasks.Task.Yield(); throw new System.ArgumentException(\"gain\"); }")]
    public async Task ReportsCSharpEntryExceptionAsync(string code)
        => await CheckExceptionAsync("csharp", code, "System.ArgumentException").ConfigureAwait(true);

    /// <summary>関数内の例外と、呼び出す前のモジュール初期化失敗を区別します。</summary>
    /// <returns>Python の例外発生箇所の判定です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_PYTHON")]
    public async Task ReportsOnlyPythonEntryExceptionsAsync()
    {
        await CheckExceptionAsync("python", "def run() -> int:\n    raise ValueError('gain')", "ValueError").ConfigureAwait(true);
        await CheckExceptionAsync("python", "raise ValueError('gain')\ndef run() -> int:\n    return 1", null).ConfigureAwait(true);
    }

    /// <summary>Promise の失敗を取得し、モジュール初期化中の同じ型の例外を除外します。</summary>
    /// <returns>JavaScript の例外発生箇所の判定です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_NODE")]
    public async Task ReportsOnlyJavaScriptEntryExceptionsAsync()
    {
        await CheckExceptionAsync("javascript", "export async function run() { throw new RangeError('gain'); }", "RangeError").ConfigureAwait(true);
        await CheckExceptionAsync("javascript", "throw new RangeError('gain'); export function run() { return 1; }", null).ConfigureAwait(true);
    }

    /// <summary>試験用の子プロセスから戻った型を、エラーメッセージとは独立に確認します。</summary>
    /// <returns>到着した一回の結果の照合です。</returns>
    private static async Task CheckExceptionAsync(string language, string code, string? expected, CancellationToken cancellationToken = default)
    {
        WorkflowFixture fixture = CustomNodeTests.Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ScriptTrials trials = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sessions = trials.ConfigureAwait(true);
        ScriptAnalysisRequest source = CustomNodeTests.Request(language) with { Code = code };
        ScriptAnalysis analysis = await ScriptAnalysisService.AnalyzeAsync(source, cancellationToken).ConfigureAwait(true);
        Assert.Empty(analysis.Diagnostics);
        Guid id = Guid.NewGuid(), instance = fixture.Peers.LocalInstanceId;
        ScriptTrialRequest request = new(id, instance, new(source, "Test", [], analysis), new Dictionary<string, NodeValue>(StringComparer.Ordinal));
        Assert.True(trials.Start(request, fixture.Registry, "a", instance));
        ScriptTrialState state = await WaitAsync(trials, id, true, cancellationToken).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, state.Result!.Outcome);
        Assert.Equal("script.executionFailed", state.Result.ReasonCode);
        Assert.Equal(expected, state.ExceptionType);
    }

    /// <summary>応答が失われた場合は再照会でき、明示的な受領後も同じ ID で二重実行しません。</summary>
    /// <returns>実際の子プロセスで受領前後の再照会・重複判定を確認します。</returns>
    [Fact]
    public async Task AcknowledgingAResultReleasesOnlyThatResultAndKeepsTheOperationIdAsync()
    {
        WorkflowFixture fixture = CustomNodeTests.Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ScriptTrials trials = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sessions = trials.ConfigureAwait(true);
        ScriptAnalysisRequest source = CustomNodeTests.Request("csharp");
        ScriptAnalysis analysis = await ScriptAnalysisService.AnalyzeAsync(source).ConfigureAwait(true);
        Guid id = Guid.NewGuid(), instance = fixture.Peers.LocalInstanceId;
        ScriptTrialRequest first = new(id, instance, new(source, "Test", [], analysis),
            new Dictionary<string, NodeValue>(StringComparer.Ordinal) { [ScriptInputPorts.Name("level")] = NodeValue.FromObject(5) });
        Assert.True(trials.Start(first, fixture.Registry, "a", instance));
        Assert.NotNull((await WaitAsync(trials, id, true).ConfigureAwait(true)).Result);
        Assert.Equal(5, trials.Read(id).Result!.Outputs["value"].Json.GetInt32());
        ScriptTrialRequest next = first with { OperationId = Guid.NewGuid(), ReceivedSessionId = id };
        Assert.False(trials.Start(next, fixture.Registry, "a", Guid.NewGuid()));
        Assert.NotNull(trials.Read(id).Result);
        Assert.True(trials.Start(next, fixture.Registry, "a", instance));
        Assert.Throws<KeyNotFoundException>(() => trials.Read(id));
        Assert.False(trials.Control(new(id, 0, "stop")));
        Assert.False(trials.Start(first, fixture.Registry, "a", instance));
        Assert.Equal(5, (await WaitAsync(trials, next.OperationId, true).ConfigureAwait(true)).Result!.Outputs["value"].Json.GetInt32());
    }

    /// <summary>停止位置の値を表示するために利用者の ToString を実行してはいけません。</summary>
    /// <returns>変数を読み取った後も元の処理が完了することの確認です。</returns>
    [Fact]
    public async Task ReadingLocalsDoesNotInvokeUserFormattingAsync()
    {
        WorkflowFixture fixture = CustomNodeTests.Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ScriptTrials trials = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sessions = trials.ConfigureAwait(true);
        ScriptAnalysisRequest source = new("csharp", "public static int Run()\n{\n    object probe = new Probe();\n    return probe is Probe ? 1 : 0;\n}",
            Files: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Probe.cs"] = "class Probe { public override string ToString() => throw new System.Exception(); }",
            });

        ScriptAnalysis analysis = await ScriptAnalysisService.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Empty(analysis.Diagnostics);
        Guid id = Guid.NewGuid();
        Guid instance = fixture.Peers.LocalInstanceId;
        ScriptTrialRequest request = new(id, instance, new(source, "Test", [], analysis), new Dictionary<string, NodeValue>(StringComparer.Ordinal), ["Main.cs:4"]);
        Assert.True(trials.Start(request, fixture.Registry, "a", instance));
        ScriptTrialState stopped = await WaitAsync(trials, id, false).ConfigureAwait(true);
        Assert.NotNull(stopped.Pause);
        Assert.Equal("…", stopped.Pause.Variables["probe"]);
        Assert.True(trials.Control(new(id, stopped.Pause.Sequence, "continue")));
        ScriptTrialState end = await WaitAsync(trials, id, true).ConfigureAwait(true);
        Assert.Equal(1, end.Result!.Outputs["value"].Json.GetInt32());
    }

    /// <summary>Roslyn の停止点が補助ファイルの行と変数を保持します。</summary>
    /// <returns>C# ワーカーの試験です。</returns>
    [Fact]
    public async Task CSharpStepsAsync() => await DebugAsync("csharp").ConfigureAwait(true);

    /// <summary>相対 import したモジュールでも Python の実行位置を返します。</summary>
    /// <returns>Python ワーカーの試験です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_PYTHON")]
    public async Task PythonStepsAsync() => await DebugAsync("python").ConfigureAwait(true);

    /// <summary>別スレッドから Node.js の実行を停止・再開できます。</summary>
    /// <returns>JavaScript ワーカーの試験です。</returns>
    [ExternalRuntimeFact("CONTENTS_TEST_NODE")]
    public async Task JavaScriptStepsAsync() => await DebugAsync("javascript").ConfigureAwait(true);

    /// <summary>開始の重複・古い停止位置への再開を拒否し、別セッションは続行します。</summary>
    /// <returns>入力と実行結果の照合です。</returns>
    private static async Task DebugAsync(string language, CancellationToken cancellationToken = default)
    {
        WorkflowFixture fixture = CustomNodeTests.Create();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ScriptTrials trials = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sessions = trials.ConfigureAwait(true);
        ScriptAnalysisRequest code = CustomNodeTests.Request(language);
        ScriptAnalysis analysis = await ScriptAnalysisService.AnalyzeAsync(code, cancellationToken).ConfigureAwait(true);
        string helper = Assert.Single(code.Files!).Key;
        Guid instance = fixture.Peers.LocalInstanceId;
        ScriptTrialRequest request = new(Guid.NewGuid(), instance, new(code, "Test", ["level"], analysis),
            new Dictionary<string, NodeValue>(StringComparer.Ordinal) { [ScriptInputPorts.Name("level")] = NodeValue.FromObject(5) }, [helper + ":2"]);
        Assert.False(trials.Start(request, fixture.Registry, "a", Guid.NewGuid()));
        Assert.True(trials.Start(request, fixture.Registry, "a", instance));
        Assert.False(trials.Start(request, fixture.Registry, "a", instance));
        Guid id = request.OperationId;
        ScriptTrialState first = await WaitAsync(trials, id, false, cancellationToken).ConfigureAwait(true);
        Assert.True(first.Pause is not null, JsonSerializer.Serialize(first));
        Assert.Equal(helper, first.Pause.File);
        Assert.Equal(2, first.Pause.Line);
        Assert.Equal("5", first.Pause.Variables["n"]);
        Assert.True(2 <= first.Pause.Stack.Count, JsonSerializer.Serialize(first.Pause));
        Assert.True(trials.Control(new(id, first.Pause.Sequence, "step")));
        ScriptTrialState second = await WaitAsync(trials, id, false, cancellationToken).ConfigureAwait(true);
        Assert.NotNull(second.Pause);
        Assert.Equal(3, second.Pause.Line);
        Assert.Equal("5", second.Pause.Variables["result"]);
        Assert.False(trials.Control(new(id, first.Pause.Sequence, "continue")));
        Guid other = Guid.NewGuid();
        Assert.True(trials.Start(request with { OperationId = other }, fixture.Registry, "a", instance));
        Assert.NotNull((await WaitAsync(trials, other, false, cancellationToken).ConfigureAwait(true)).Pause);
        Assert.True(trials.Control(new(other, 0, "stop")));
        Assert.NotEqual(EOutcome.Succeeded, (await WaitAsync(trials, other, true, cancellationToken).ConfigureAwait(true)).Result!.Outcome);
        Assert.True(trials.Control(new(id, second.Pause.Sequence, "continue")));
        ScriptTrialState last = await WaitAsync(trials, id, false, cancellationToken).ConfigureAwait(true);
        Assert.Equal(5, last.Result!.Outputs["value"].Json.GetInt32());
    }

    /// <summary>固定時間待たずに停止通知か終了を待ちます。試験を打ち切る上限は通常実行の期限に解析時間を加えます。</summary>
    /// <returns>最初に確認できた停止または終了です。</returns>
    private static async Task<ScriptTrialState> WaitAsync(ScriptTrials trials, Guid id, bool completion, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        while (!timeout.IsCancellationRequested)
        {
            ScriptTrialState state = trials.Read(id);
            if (state.Result is not null || (!completion && state.Pause is not null))
            {
                return state;
            }
            await Task.Delay(40, timeout.Token).ConfigureAwait(true);
        }
        throw new TimeoutException();
    }
}
