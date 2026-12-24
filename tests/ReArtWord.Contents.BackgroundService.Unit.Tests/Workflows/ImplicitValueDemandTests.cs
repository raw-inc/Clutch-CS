using System.Collections.Concurrent;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Control;
using ReArtWord.Contents.BackgroundService.Nodes.Control.Iteration;
using ReArtWord.Contents.BackgroundService.Nodes.Data;
using ReArtWord.Contents.BackgroundService.Nodes.Values;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Unit.Tests.State;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>到着済みの入力から、別の開始信号を出さずに同じ要求内の値を補えるか確認します。</summary>
public sealed class ImplicitValueDemandTests
{
    private static readonly string[] items = ["1", "2"];

    /// <summary>明示開始の有無や配線順によらず、押下ごとに現在の選択値を一度だけ使用します。</summary>
    /// <returns>未押下の参照と切替後の参照で後続に渡った値です。</returns>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task InputReadsCurrentChoiceOncePerRequestAsync(bool on, bool explicitStart, bool indirect)
    {
        ConcurrentQueue<(Guid Request, string? Value)> calls = new();
        WorkflowFixture fixture = Create((context, _) =>
        {
            calls.Enqueue((context.CausationId, context.Inputs["value"].GetString()));
            return ValueTask.FromResult(NodeResult.Success());
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        WorkflowDefinition definition = Definition();
        if (explicitStart)
        {
            definition = definition with { Wires = [.. definition.Wires, new("source", "start", "sink", "trigger")] };
        }
        if (indirect)
        {
            const string choice = "choice";
            definition = definition with
            {
                Nodes = [.. definition.Nodes, Node("comment", "value.comment")],
                Wires = [new("comment", "value", "key", "input2"), .. definition.Wires.Reverse().Select(wire =>
                    wire.FromNode is choice ? wire with { ToNode = "comment", ToPort = "value" }
                                            : wire)],
            };
        }
        CompiledWorkflow workflow = ValueMergeFixture.Compile(fixture, definition);
        if (on)
        {
            _ = await fixture.Engine.ExecuteAsync(workflow, "flag", new Dictionary<string, NodeValue> { ["trigger"] = NodeValue.FromObject(true) }).ConfigureAwait(true);
        }
        Assert.Empty(calls);
        for (int index = 0; index < 2; index++)
        {
            ExecutionReport report = await fixture.Engine.ExecuteAsync(workflow, "source").ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, report.Outcome);
            Assert.Equal(index + 1, calls.Count);
            Assert.Equal(on ? "AL"
                            : "AR", calls.Last().Value);
        }
        Assert.Equal(2, calls.Select(call => call.Request).Distinct().Count());
    }

    /// <summary>別のボタンの押下や明示した開始信号がなければ、先にデータが届いても処理しません。</summary>
    /// <returns>未着のまま終了した要求で副作用がないことを確認します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingEventCannotBeSynthesizedAsync(bool waitForTrigger)
    {
        int calls = 0;
        WorkflowFixture fixture = Create((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(NodeResult.Success());
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        WorkflowDefinition definition = Definition();
        if (waitForTrigger)
        {
            definition = definition with { Wires = [.. definition.Wires, new("choice", "start", "key", "trigger")] };
        }
        else
        {
            definition = definition with
            {
                Nodes = [.. definition.Nodes, Node("other", "control.button")],
                Wires = [.. definition.Wires.Where(wire => wire.ToNode is not "choice"), new("other", "value", "choice", "input1")],
            };
        }
        ExecutionReport report = await fixture.Engine.ExecuteAsync(ValueMergeFixture.Compile(fixture, definition), "source").ConfigureAwait(true);
        Assert.Equal(0, calls);
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        Assert.Contains(report.Nodes.Single(node => node.NodeId is "key").Targets, target => target.Result.ReasonCode is "input.eventPending");
    }

    /// <summary>押されていないボタンの合流を待つ間は、別入力を作るための外部処理も始めません。</summary>
    /// <returns>親の並び順に関係なく、未着の事象には副作用がないことを確認します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitingForAnotherEventDoesNotRunSiblingActionAsync(bool reverse)
    {
        ConcurrentQueue<string> calls = new();
        WorkflowFixture fixture = new(new ButtonNode(), new ValueMergeNode(), new ValueMergeFixture.Probe((context, _) =>
        {
            calls.Enqueue(context.NodeId);
            return ValueTask.FromResult(NodeResult.Success(NodeValue.FromObject("side effect")));
        }));

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        WireDefinition[] wires = [new("source", "value", "sink", "number"), new("load", "value", "sink", "address"),
            new("other", "value", "choice", "input1"), new("choice", "value", "sink", "value")];
        if (reverse)
        {
            Array.Reverse(wires);
        }
        CompiledWorkflow workflow = ValueMergeFixture.Compile(fixture, new("wait", "Wait for input",
            [Node("source", "control.button"), Node("other", "control.button"), Node("choice", "control.valueMerge"),
             Node("load", "test.value"), Node("sink", "test.value")], wires));
        ExecutionReport report = await fixture.Engine.ExecuteAsync(workflow, "source").ConfigureAwait(true);
        Assert.Empty(calls);
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        Assert.Contains(report.Nodes.Single(node => node.NodeId is "sink").Targets, target => target.Result.ReasonCode is "input.eventPending");
    }

    /// <summary>前段の反復で集めた値と別の合流を、次の反復から同じ要求のまま参照します。</summary>
    /// <returns>一つ目の値だけ直り、要素ごとの処理が抜ける回帰を検出します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryElementReadsTheAggregateAndCurrentSelectionAsync(bool parallel)
    {
        ConcurrentQueue<string> seen = new();
        ValueMergeFixture.Probe sink = new((context, _) =>
        {
            string text = context.Inputs["value"].GetString()!;
            Assert.Equal(["1R", "2R"], context.Inputs["address"].Json.EnumerateArray().Select(item => item.GetString()));
            seen.Enqueue(text);
            return ValueTask.FromResult(NodeResult.Success(NodeValue.FromObject(text)));
        });

        ForEachNode loop = new(parallel);
        WorkflowFixture fixture = new(new ButtonNode(), new ToggleButtonNode(new TestStateStore()), new IfNode(), new IfNode(true),
            new ConstantValueNode(), new ValueMergeNode(), new ConcatNode(), loop, new ForEachEndNode(), sink);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        fixture.Engine.RetainedValues = new TestStateStore();
        WorkflowDefinition graph = Definition();
        NodeDefinition source = Node("source", "control.button") with
        {
            Inputs = new Dictionary<string, NodeValue> { ["value"] = NodeValue.FromObject(items) },
        };

        graph = graph with
        {
            Nodes = [source, .. graph.Nodes.Where(node => node.Id is not ("source" or "sink")), Node("first", loop.Descriptor.Type),
                Node("first-end", IterationNodeTypes.End), Node("second", loop.Descriptor.Type), Node("format", "data.concat"),
                Node("other-choice", "control.valueMerge"), Node("sink", "test.value"), Node("end", IterationNodeTypes.End)],
            Wires = [.. graph.Wires.Where(wire => wire.FromNode is not ("source" or "key")),
                new("source", "value", "first", "value"), new("first", "item", "key", "input1"), new("first", "loop", "first-end", "loop"),
                new("key", "value", "first-end", "value"), new("first-end", "value", "second", "value"),
                new("second", "item", "format", "input1"), new("left", "value", "other-choice", "input1"), new("right", "value", "other-choice", "input2"),
                new("other-choice", "value", "format", "input2"), new("format", "value", "sink", "value"), new("first-end", "value", "sink", "address"),
                new("second", "loop", "end", "loop"), new("sink", "value", "end", "value")],
        };

        ExecutionReport report = await fixture.Engine.ExecuteAsync(ValueMergeFixture.Compile(fixture, graph), "source").ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        Assert.Equal(["1RR", "2RR"], seen.Order(StringComparer.Ordinal));
        Assert.Equal(2, Assert.Single(report.Nodes, node => node.NodeId is "end").Targets.Single().Result.Outputs["value"].Json.GetArrayLength());
        Assert.Empty(fixture.Engine.Active());
    }

    /// <summary>値の読み取りと、押下時の状態保存を区別できる実行環境です。</summary>
    /// <returns>合流先だけを試験用の処理に置き換えた構成です。</returns>
    private static WorkflowFixture Create(Func<NodeExecutionContext, CancellationToken, ValueTask<NodeResult>> observe)
    {
        WorkflowFixture fixture = new(new ButtonNode(), new ToggleButtonNode(new TestStateStore()), new IfNode(), new IfNode(true),
            new ConstantValueNode(), new ValueMergeNode(), new ConcatNode(), new CommentNode(), new WorkflowFixture.ActionNode(observe, required: true));
        fixture.Engine.RetainedValues = new TestStateStore();
        return fixture;
    }

    /// <summary>一方の入力だけが到着し、他方は現在のトグルから求められる配線です。</summary>
    /// <returns>明示開始を使わない最小構成です。</returns>
    private static WorkflowDefinition Definition() => new("implicit", "Implicit input",
        [Node("source", "control.button") with { Inputs = new Dictionary<string, NodeValue> { ["value"] = NodeValue.FromObject("A") } },
         Node("flag", "control.toggleButton") with
         {
             Inputs = new Dictionary<string, NodeValue> { ["offValue"] = NodeValue.FromObject(false), ["onValue"] = NodeValue.FromObject(true) },
         },
         Node("yes", "control.ifStart"), Node("no", "control.ifNotStart"), Node("left", "value.constant", """{"text":"L"}"""),
         Node("right", "value.constant", """{"text":"R"}"""), Node("choice", "control.valueMerge"), Node("key", "data.concat"), Node("sink", "test.action")],
        [new("flag", "value", "yes", "condition"), new("flag", "value", "no", "condition"), new("yes", "start", "left", "trigger"),
         new("no", "start", "right", "trigger"), new("left", "value", "choice", "input1"), new("right", "value", "choice", "input2"),
         new("source", "value", "key", "input1"), new("choice", "value", "key", "input2"), new("key", "value", "sink", "value")]);

    /// <summary>ノードの既定値を使った定義を作ります。</summary>
    /// <returns>試験に使うノードです。</returns>
    private static NodeDefinition Node(string id, string type, string settings = "{}") => WorkflowFixture.Definition(id, type, settings);
}
