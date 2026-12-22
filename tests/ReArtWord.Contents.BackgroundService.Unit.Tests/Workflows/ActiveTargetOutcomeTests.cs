using System.Collections.Concurrent;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Control;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>入口の成功、配送前の未達、選択しなかった経路を区別します。</summary>
public sealed class ActiveTargetOutcomeTests
{
    /// <summary>利用可能な候補がないときも、選択されなかった枝は全体の失敗に含めません。</summary>
    /// <returns>実行した枝と配送されなかった枝の両方の結果です。</returns>
    [Theory]
    [InlineData(true, false, EOutcome.Failed)]
    [InlineData(true, true, EOutcome.Succeeded)]
    [InlineData(false, false, EOutcome.Succeeded)]
    public async Task OnlyASelectedBranchNeedsAnAvailableTargetAsync(bool selected, bool available, EOutcome expected)
    {
        ConcurrentBag<string> calls = [];
        await using WorkflowFixture fixture = Create();
        if (available)
        {
            fixture.Peers.Others = [new("b", Guid.NewGuid(), "host-b", "127.0.0.2", 0, EPeerStatus.Ready, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow)];
        }
        fixture.Dispatcher.Handler = (request, _) =>
        {
            calls.Add(request.Node.Id);
            return Task.FromResult(NodeResult.Success(NodeValue.FromObject(1), selected ? "true"
                                                                                        : "false"));
        };

        NodeDefinition remote = WorkflowFixture.Definition("remote") with { Target = new(EExecutionScope.Any, ["b"]) };
        CompilationResult plan = fixture.Compiler.Compile(new("flow", "Routing",
            [WorkflowFixture.Definition("start"), WorkflowFixture.Definition("local"), remote],
            [new("start", "value", "remote", "value", "true"), new("start", "value", "local", "value")]));
        Assert.Empty(plan.Issues);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(plan.Workflow!, "start");
        Assert.Equal(expected, report.Outcome);
        Assert.Single(calls, id => id is "local");
        Assert.Single(calls, id => id is "start");
        TargetNodeResult target = Assert.Single(report.Nodes.Single(node => node.NodeId is "remote").Targets);
        if (selected && available)
        {
            Assert.Single(calls, id => id is "remote");
            Assert.Equal("b", target.PeerId);
            Assert.Equal(EOutcome.Succeeded, target.Result.Outcome);
        }
        else
        {
            Assert.DoesNotContain("remote", calls);
            Assert.Equal(EOutcome.NotExecuted, target.Result.Outcome);
            Assert.Equal(selected, target.Result.ReasonCode is "target.unavailable");
        }
    }

    /// <summary>全対象の一部で配送を拒否された場合と、応答を失った場合の判定は異なります。</summary>
    /// <returns>受付済みの成功と未達理由を各 Peer に残し、再送しないことを検査します。</returns>
    [Theory]
    [InlineData(EOutcome.NotExecuted, EOutcome.Failed)]
    [InlineData(EOutcome.Unknown, EOutcome.Unknown)]
    [InlineData(EOutcome.Cancelled, EOutcome.Cancelled)]
    public async Task PartialResultsKeepTheOutcomeOfEachTargetAsync(EOutcome rejected, EOutcome expected)
    {
        await using WorkflowFixture fixture = Create();
        fixture.Peers.Others = [new("b", Guid.NewGuid(), "host-b", "127.0.0.2", 0, EPeerStatus.Ready, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow)];
        ConcurrentBag<string> calls = [];
        fixture.Dispatcher.Handler = (request, _) =>
        {
            calls.Add(request.TargetPeerId);
            const string local = "a";
            return Task.FromResult(request.TargetPeerId is local ? NodeResult.Success()
                                                                 : NodeResult.Failure("fixture.rejected", "Rejected", rejected));
        };

        NodeDefinition entry = WorkflowFixture.Definition("all") with { Target = new(EExecutionScope.All, ["a", "b"]) };
        CompilationResult plan = fixture.Compiler.Compile(new("flow", "All", [entry], []));
        Assert.Empty(plan.Issues);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(plan.Workflow!);
        Assert.Equal(expected, report.Outcome);
        Assert.Equal(["a", "b"], calls.Order(StringComparer.Ordinal));
        NodeExecutionReport node = Assert.Single(report.Nodes);
        Assert.Equal(EOutcome.Succeeded, Assert.Single(node.Targets, result => result.PeerId is "a").Result.Outcome);
        Assert.Equal(rejected, Assert.Single(node.Targets, result => result.PeerId is "b").Result.Outcome);
    }

    /// <summary>未実行だけで終わった場合に、処理を開始して失敗したとは報告しません。</summary>
    /// <returns>候補不在のため配送しなかったことの確認です。</returns>
    [Fact]
    public async Task NoStartedNodeRemainsNotExecutedAsync()
    {
        await using WorkflowFixture fixture = Create();
        NodeDefinition only = WorkflowFixture.Definition("only") with { Target = new(EExecutionScope.Any, ["absent"]) };
        CompilationResult plan = fixture.Compiler.Compile(new("flow", "No target", [only], []));
        Assert.Empty(plan.Issues);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(plan.Workflow!);
        Assert.Equal(EOutcome.NotExecuted, report.Outcome);
        Assert.Equal("target.unavailable", Assert.Single(Assert.Single(report.Nodes).Targets).Result.ReasonCode);
    }

    /// <summary>配送前の拒否は未達ですが、指定どおりの間引きは失敗にしません。</summary>
    /// <returns>実行先の個別の未実行と、要求全体の結果を別々に確認します。</returns>
    [Theory]
    [InlineData("execution.maintenance", EOutcome.Failed)]
    [InlineData("execution.target", EOutcome.Failed)]
    [InlineData("safety.capacity", EOutcome.Failed)]
    [InlineData("safety.dropped", EOutcome.Succeeded)]
    [InlineData("overlap.replaced", EOutcome.Succeeded)]
    public async Task RejectionAndIntentionalOmissionAreDistinctAsync(string reason, EOutcome expected)
    {
        await using WorkflowFixture fixture = Create();
        fixture.Dispatcher.Handler = (request, _) =>
        {
            const string sink = "sink";
            if (request.Node.Id is sink)
            {
                return Task.FromResult(NodeResult.Failure(reason, "Skipped", EOutcome.NotExecuted));
            }
            return Task.FromResult(NodeResult.Success(NodeValue.FromObject(1)));
        };

        CompilationResult plan = fixture.Compiler.Compile(new("flow", "Skip", [WorkflowFixture.Definition("start"), WorkflowFixture.Definition("sink")],
            [new("start", "value", "sink", "value")]));
        Assert.Empty(plan.Issues);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(plan.Workflow!, "start");
        Assert.Equal(expected, report.Outcome);
        NodeResult result = Assert.Single(report.Nodes.Single(node => node.NodeId is "sink").Targets).Result;
        Assert.Equal(EOutcome.NotExecuted, result.Outcome);
        Assert.Equal(reason, result.ReasonCode);
    }

    /// <summary>別のデータが先に届いても、合流待ちの間は候補不在を配送の失敗にしません。</summary>
    /// <returns>実行先の有無にかかわらず、合流に依存する後続まで待機の理由を保持することを確認します。</returns>
    [Theory]
    [InlineData("a")]
    [InlineData("missing")]
    public async Task PendingEventTakesPrecedenceOverTargetSelectionAsync(string peer)
    {
        ValueMergeFixture.Probe operation = new(static (_, _) => ValueTask.FromResult(ValueMergeFixture.Result(NodeValue.FromObject(1))));
        WorkflowFixture fixture = new(operation, new ValueMergeNode());
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        NodeDefinition sink = WorkflowFixture.Definition("sink", "test.value") with { Target = new(EExecutionScope.Any, [peer]) };
        CompiledWorkflow workflow = ValueMergeFixture.Compile(fixture, new("pending", "Pending",
            [WorkflowFixture.Definition("source", "test.value"), WorkflowFixture.Definition("other", "test.value"),
                WorkflowFixture.Definition("merge", "control.valueMerge"), sink, WorkflowFixture.Definition("child", "test.value")],
            [new("other", "value", "merge", "input1"), new("merge", "value", "sink", "value"), new("source", "value", "sink", "number"),
                new("sink", "value", "child", "value"), new("source", "value", "child", "number")]));
        ExecutionReport report = await fixture.Engine.ExecuteAsync(workflow, "source").ConfigureAwait(true);
        foreach (string id in new[] { "sink", "child" })
        {
            NodeExecutionReport node = Assert.Single(report.Nodes, item => string.Equals(item.NodeId, id, StringComparison.Ordinal));
            Assert.Equal("input.eventPending", Assert.Single(node.Targets).Result.ReasonCode);
        }
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
    }

    /// <summary>実行先の選択と結果の集約には通常のエンジンを使います。</summary>
    /// <returns>配送の記録先だけを差し替えられる試験用の構成です。</returns>
    private static WorkflowFixture Create() => new(new WorkflowFixture.ActionNode(static (_, _) => ValueTask.FromResult(NodeResult.Success())));
}
