using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Debugging;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>一件の入力に対し、別 Core での一覧取得と反復処理の両方で条件付きの値を使います。</summary>
public sealed class ImplicitValueProcessTests(ITestOutputHelper output)
{
    /// <summary>保存した配線を変えずに通常実行と再参加後の診断実行を比較します。</summary>
    /// <returns>受信した POST の件数と、反復結果に残る各入力の確認です。</returns>
    [Fact]
    public async Task ConditionalSettingsAndElementValuesSurviveRejoinAsync()
    {
        using ControlledHttpEndpoint selected = new(), unused = new();
        FailoverCluster cluster = new(output, "abc");
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync("abc").ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        CorePeer origin = cluster["a"];
        WorkflowDefinition definition = Definition(cluster["b"].InterfaceId, selected.Url, unused.Url);
        WorkflowSaveResult saved = await origin.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
        await cluster.JoinAsync().ConfigureAwait(true);
        await VerifyAsync(origin, definition.Id, saved.Revision!, selected, unused).ConfigureAwait(true);
        await cluster.StopAsync("b").ConfigureAwait(true);
        await cluster.StartAsync("b").ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        WorkflowDebugRequest arm = new(Guid.NewGuid(), definition.Id);
        WorkflowDebugView capture = await origin.PostAsync<WorkflowDebugView>("workflow-debug.arm", arm).ConfigureAwait(true);
        Assert.Equal(EWorkflowDebugState.Armed, capture.State);
        await VerifyAsync(origin, definition.Id, saved.Revision!, selected, unused).ConfigureAwait(true);
        await cluster.UntilAsync("debug capture", async token =>
            (await origin.GetAsync<WorkflowDebugView>("workflow-debug.read", new WorkflowDebugQuery(arm.OperationId, Limit: 50), token).ConfigureAwait(false)).State == EWorkflowDebugState.Completed).ConfigureAwait(true);
    }

    /// <summary>旧版で有効にした配線を再保存せず、同じ DB に対する新しい要求だけを実行します。</summary>
    /// <returns>比較用 Core を指定しない場合も、通常の再起動を同じ手順で確認します。</returns>
    [Fact]
    public async Task SavedImplicitDependenciesNeedNoRewiringAfterUpgradeAsync()
    {
        using ControlledHttpEndpoint selected = new(), unused = new();
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        string? previous = Environment.GetEnvironmentVariable("CONTENTS_VALUE_COMPAT_CORE");
        CorePeer first = new(cluster, "a", port, true, executablePath: previous);
        WorkflowDefinition definition = Definition(first.InterfaceId, selected.Url, unused.Url, "a", "a") with { Enabled = true };
        string revision;
        await using (((IAsyncDisposable)first).ConfigureAwait(true))
        {
            await first.StartAsync().ConfigureAwait(true);
            WorkflowSaveResult saved = await first.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
            Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
            revision = Assert.IsType<string>(saved.Revision);
            await VerifyAsync(first, definition.Id, revision, selected, unused, "a", "a").ConfigureAwait(true);
        }
        CorePeer upgraded = new(cluster, "a", port, false);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = upgraded.ConfigureAwait(true);
        await upgraded.StartAsync().ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
        {
            // 保存版の読取りは参加途中でも可能です。自動復帰後に新規実行を受け付けられる状態まで確認します。
            JsonElement status = await upgraded.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            string stateName = "status", ready = "ready";
            if (!string.Equals(status.GetProperty(stateName).GetString(), ready, StringComparison.Ordinal))
            {
                return false;
            }
            JsonElement state = await upgraded.GetAsync<JsonElement>("workflows.read", definition.Id, token).ConfigureAwait(false);
            return string.Equals(revision, state.GetProperty("effectiveRevision").GetString(), StringComparison.Ordinal);
        }).ConfigureAwait(true);
        Assert.False(selected.Pending);
        await VerifyAsync(upgraded, definition.Id, revision, selected, unused, "a", "a").ConfigureAwait(true);
    }

    /// <summary>実行の成功だけでなく、実際の要求本文と、別の Core で作った全要素の値を確認します。</summary>
    /// <returns>選択した宛先への一度だけの配送と、各要素の出力です。</returns>
    private static async Task VerifyAsync(CorePeer origin, string workflow, string revision, ControlledHttpEndpoint selected, ControlledHttpEndpoint unused,
        string lookup = "b", string format = "c"){
        WorkflowRunRequest request = new(Guid.NewGuid(), workflow, revision, "button", new Dictionary<string, NodeValue> { ["value"] = NodeValue.FromObject("query") });
        WorkflowRunStatus run = await origin.PostAsync<WorkflowRunStatus>("runs.start", request).ConfigureAwait(true);
        Assert.True(run.Running || run.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(run));
        int calls = 0;
        await CorePeer.WaitAsync(async token =>
        {
            Assert.False(unused.Pending);
            if (selected.Pending)
            {
                Assert.Equal(1, ++calls);
                Assert.Equal("query", await selected.AcceptAsync(token).ConfigureAwait(false));
                await selected.ReplyAsync("""["first","second"]""", token).ConfigureAwait(false);
            }
            run = await origin.GetAsync<WorkflowRunStatus>("runs.read", request.OperationId.ToString("D"), token).ConfigureAwait(false);
            return !run.Running;
        }).ConfigureAwait(true);
        Assert.Equal(1, calls);
        Assert.False(selected.Pending);
        Assert.False(unused.Pending);
        Assert.True(run.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(run));
        ExecutionReport report = Assert.IsType<ExecutionReport>(run.Report);
        Assert.Equal(lookup, Assert.Single(report.Nodes.Single(node => node.NodeId is "lookup").Targets).PeerId);
        Assert.Equal(format, Assert.Single(report.Nodes.Single(node => node.NodeId is "format").Targets).PeerId);
        JsonElement values = Assert.Single(report.Nodes.Single(node => node.NodeId is "end").Targets).Result.Outputs["value"].Json;
        Assert.Equal(["first-R", "second-R"], values.EnumerateArray().Select(item => item.GetString()));
    }

    /// <summary>URL は設定端子から、接尾辞は通常の値端子から要求し、どちらも開始線を使いません。</summary>
    /// <returns>選択しなかった URL への送信も試験側で検知できる定義です。</returns>
    private static WorkflowDefinition Definition(string interfaceId, string url, string unused, string lookup = "b", string format = "c")
    {
        JsonElement empty = JsonSerializer.SerializeToElement(new { });
        return new("implicit-lookup", "Implicit lookup", [
            new("button", "control.button", empty, Target: new(EExecutionScope.One, ["a"])),
            new("flag", "control.toggleButton", empty, Inputs: new Dictionary<string, NodeValue> { ["offValue"] = NodeValue.FromObject(false), ["onValue"] = NodeValue.FromObject(true) }),
            new("if", "control.if", empty),
            new("right", "value.constant", JsonSerializer.SerializeToElement(new { text = url })),
            new("left", "value.constant", JsonSerializer.SerializeToElement(new { text = unused })),
            new("choice", "control.valueMerge", empty),
            new("lookup", "http.request", JsonSerializer.SerializeToElement(new
            {
                interfaceId, localAddress = "127.0.0.1", url = unused, method = "POST", authentication = "none", responseBodyFormat = "json", timeoutMs = 0,
            }), Target: new(EExecutionScope.One, [lookup])),
            new("loop", IterationNodeTypes.ParallelForEach, empty),
            new("suffix", "value.constant", JsonSerializer.SerializeToElement(new { text = "-R" })),
            new("ending", "control.valueMerge", empty),
            new("format", "data.concat", empty, Target: new(EExecutionScope.One, [format])),
            new("end", IterationNodeTypes.End, empty)],
            [new("flag", "value", "if", "condition"), new("if", "trueStart", "left", "trigger"), new("if", "falseStart", "right", "trigger"),
             new("left", "value", "choice", "input1"), new("right", "value", "choice", "input2"),
             new("button", "value", "lookup", "value"), new("choice", "value", "lookup", "$settings.url"),
             new("lookup", "body", "loop", "value"), new("if", "falseStart", "suffix", "trigger"), new("suffix", "value", "ending", "input1"),
             new("loop", "item", "format", "input1"), new("ending", "value", "format", "input2"),
             new("loop", "loop", "end", "loop"), new("format", "value", "end", "value")]);
    }
}
