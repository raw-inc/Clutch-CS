using System.Collections.Concurrent;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Control;
using ReArtWord.Contents.BackgroundService.Nodes.Control.Iteration;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using Xunit;
using Xunit.Sdk;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>失敗、取消、上限、対象変更が反復の成功や暗黙再実行にならないことを確認します。</summary>
public sealed class IterationFailureTests
{
    /// <summary>二件目の開始より先に反復が失敗した場合は、待機のタイムアウトではなく元の理由を返します。</summary>
    /// <returns>実行結果から取得した失敗理由です。</returns>
    [Fact]
    public async Task MissingEntryReportsTheActualIterationFailureAsync()
    {
        TaskCompletionSource missing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkflowFixture fixture = IterationTests.Create((context, _) =>
        {
            int value = context.Inputs["value"].Json.GetInt32();
            if (value == 2)
            {
                missing.TrySetResult();
            }
            return ValueTask.FromResult(NodeResult.Failure("test.failure", "fixture"));
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        Task<ExecutionReport> running = fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, IterationTests.Definition(end: false)));
        XunitException error = await Assert.ThrowsAsync<XunitException>(() => IterationCheckpoint.WaitAsync(missing.Task, running, "二件目の開始")).ConfigureAwait(true);
        Assert.Contains("test.failure", error.Message, StringComparison.Ordinal);
        Assert.False(missing.Task.IsCompleted);
    }

    /// <summary>非成功後は残りを開始せず、不明結果を失敗へ読み替えません。</summary>
    /// <returns>一要素だけを開始した集約です。</returns>
    [Theory]
    [InlineData(EOutcome.Failed, EOutcome.Failed)]
    [InlineData(EOutcome.Unknown, EOutcome.Unknown)]
    [InlineData(EOutcome.NotExecuted, EOutcome.Failed)]
    [InlineData(EOutcome.Cancelled, EOutcome.Cancelled)]
    public async Task FailureStopsUnstartedElementsAsync(EOutcome nodeOutcome, EOutcome expected)
    {
        int calls = 0;
        WorkflowFixture fixture = IterationTests.Create((_, _) =>
        {
            calls++;
            return ValueTask.FromResult(NodeResult.Failure("test.failure", "fixture", nodeOutcome));
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, IterationTests.Definition(end: false))).ConfigureAwait(true);
        Assert.Equal(expected, report.Outcome);
        Assert.Equal(1, calls);
        IterationExecutionSummary summary = IterationTests.Loop(report).Iteration!;
        Assert.Equal(3, summary.Count);
        Assert.Equal(1, summary.Started);
        Assert.Equal(nodeOutcome, Assert.Single(summary.Items).Execution.Report!.Nodes[0].Outcome);
    }

    /// <summary>並列の一要素が失敗しても、既に開始した副作用の結果を待ちます。</summary>
    /// <returns>未開始抑止と進行中結果の確認です。</returns>
    [Fact]
    public async Task ParallelFailureAwaitsAlreadyStartedBodyAsync()
    {
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<int> calls = new();
        WorkflowFixture.ActionNode body = new(async (context, token) =>
        {
            int value = context.Inputs["value"].Json.GetInt32();
            calls.Enqueue(value);
            first.TrySetResult();
            if (calls.Count == 2)
            {
                both.TrySetResult();
            }
            if (value == 1)
            {
                await both.Task.WaitAsync(token).ConfigureAwait(false);
                return NodeResult.Failure("test.failure", "fixture");
            }
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            return NodeResult.Success(context.Inputs["value"]);
        }, required: true);

        // 失敗を返した直後は、反復側がまだその結果を集計していないことがあります。
        // 二番目を止めたまま、先頭の要素の進捗表示が回収されるまで待ちます。
        WorkflowFixture fixture = new(new ForEachNode(true), new ForEachEndNode(), body, new ProgressBarNode(new()));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        fixture.Engine.CompleteProgress = (session, _, _) =>
        {
            if (session.ScopeId != Guid.Empty)
            {
                completed.TrySetResult();
            }
            return Task.CompletedTask;
        };

        WorkflowDefinition definition = IterationTests.Definition(parallel: true);
        NodeDefinition progress = WorkflowFixture.Definition("progress", "control.progress", """{"progressScope":"iteration"}""") with
        {
            Inputs = new Dictionary<string, NodeValue> { ["total"] = NodeValue.FromObject(3) },
        };

        definition = definition with
        {
            Nodes = [.. definition.Nodes, progress],
            Wires = [.. definition.Wires, new("each", "item", "progress", "current")],
        };

        Task<ExecutionReport> running = fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, definition), cancellationToken: cancellation.Token);
        try
        {
            await IterationCheckpoint.WaitAsync(first.Task, running, "最初の要素の開始").ConfigureAwait(true);
            await IterationCheckpoint.WaitAsync(both.Task, running, "二件の並走").ConfigureAwait(true);
            await IterationCheckpoint.WaitAsync(completed.Task, running, "失敗した要素の終了").ConfigureAwait(true);
            Assert.False(running.IsCompleted);
            release.TrySetResult();
            ExecutionReport report = await running.ConfigureAwait(true);
            Assert.Equal(EOutcome.Failed, report.Outcome);
            Assert.Equal([1, 2], calls.Order());
            IterationExecutionSummary summary = IterationTests.Loop(report).Iteration!;
            Assert.Equal(2, summary.Started);
            Assert.Equal([EOutcome.Failed, EOutcome.Succeeded], summary.Items.Select(item => item.Execution.Report!.Outcome));
            NodeExecutionReport failed = Assert.Single(summary.Items[0].Execution.Report!.Nodes, node => node.NodeId is "body");
            Assert.Equal("test.failure", Assert.Single(failed.Targets).Result.ReasonCode);
        }
        finally
        {
            both.TrySetCanceled();
            release.TrySetResult();
            await cancellation.CancelAsync().ConfigureAwait(true);
            await running.ConfigureAwait(true);
        }
    }

    /// <summary>明示取消後に残りの要素を開始しません。</summary>
    /// <returns>停止を確認した結果です。</returns>
    [Fact]
    public async Task CancellationStopsFutureElementsAsync()
    {
        using CancellationTokenSource cancellation = new();
        int calls = 0;
        WorkflowFixture fixture = IterationTests.Create(async (_, token) =>
        {
            calls++;
            await cancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                return NodeResult.Success();
            }
            catch (OperationCanceledException)
            {
                return NodeResult.Failure("test.cancelled", "Stopped", EOutcome.Cancelled);
            }
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        ExecutionReport report = await fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, IterationTests.Definition(end: false)), cancellationToken: cancellation.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Cancelled, report.Outcome);
        Assert.Equal(1, calls);
    }

    /// <summary>一件開始時の実行Peer実体を全要素で維持します。</summary>
    /// <returns>途中の再参加先へ配送し直さない確認です。</returns>
    [Fact]
    public async Task PeerIdentityIsCapturedOnceForAllElementsAsync()
    {
        WorkflowFixture fixture = IterationTests.Create((context, _) => ValueTask.FromResult(NodeResult.Success(context.Inputs["value"])));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        PeerInfo remote = new("b", Guid.NewGuid(), "b-host", "127.0.0.1", 0, EPeerStatus.Ready, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow);
        fixture.Peers.Others = [remote];
        List<Guid> identities = [];
        fixture.Dispatcher.Handler = (request, token) =>
        {
            string body = "body";
            if (!string.Equals(request.Node.Id, body, StringComparison.Ordinal))
            {
                return fixture.Executor.ExecuteAsync(request, token);
            }
            identities.Add(request.TargetInstanceId);
            fixture.Peers.Others = [remote with { InstanceId = Guid.NewGuid() }];
            return Task.FromResult(NodeResult.Success(request.Inputs["value"]));
        };

        WorkflowDefinition definition = IterationTests.Definition();
        definition = definition with { Nodes = definition.Nodes.Select(node =>
        {
            string body = "body";
            if (string.Equals(node.Id, body, StringComparison.Ordinal))
            {
                return node with { Target = new(EExecutionScope.One, ["b"]) };
            }
            return node;
        }).ToArray() };

        ExecutionReport report = await fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, definition)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        Assert.Equal(3, identities.Count);
        Assert.All(identities, id => Assert.Equal(remote.InstanceId, id));
    }

    /// <summary>大量出力は有限保持で打ち切り、全件完了としません。</summary>
    /// <returns>実開始件数と上限失敗です。</returns>
    [Fact]
    public async Task CollectedOutputHasAnAggregateByteLimitAsync()
    {
        int calls = 0;
        NodeValue large = NodeValue.FromObject(new string('x', 1048576));
        WorkflowFixture fixture = IterationTests.Create((_, _) =>
        {
            calls++;
            return ValueTask.FromResult(NodeResult.Success(large));
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        WorkflowDefinition definition = IterationTests.Definition("[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20]");
        ExecutionReport report = await fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, definition)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, report.Outcome);
        Assert.InRange(calls, 1, 17);
        Assert.Equal("iteration.outputLimit", Assert.Single(IterationTests.Loop(report).Targets).Result.ReasonCode);
        Assert.True(IterationTests.Loop(report).Iteration!.Started < 20);
    }

    /// <summary>入れ子で乗算される反復にも一件の実行全体の開始上限を適用します。</summary>
    /// <returns>外側の未開始要素を残して停止します。</returns>
    [Fact]
    public async Task NestedIterationCountIsBoundedAcrossTheWholeRunAsync()
    {
        int calls = 0;
        WorkflowFixture fixture = IterationTests.Create((context, _) =>
        {
            calls++;
            return ValueTask.FromResult(NodeResult.Success(context.Inputs["value"]));
        });

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = fixture.ConfigureAwait(true);
        WorkflowDefinition original = IterationTests.Definition(System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 65)), end: false);
        NodeDefinition inner = WorkflowFixture.Definition("inner", IterationNodeTypes.ForEach) with
        {
            Inputs = new Dictionary<string, NodeValue>(StringComparer.Ordinal) { ["value"] = NodeValue.FromObject(Enumerable.Range(0, 64)) },
        };

        WorkflowDefinition definition = original with
        {
            Nodes = [original.Nodes[0], inner, original.Nodes[1]],
            Wires = [new("each", "item", "inner", "trigger"), new("inner", "item", "body", "value")],
        };

        ExecutionReport report = await fixture.Engine.ExecuteAsync(IterationTests.Compile(fixture, definition)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, report.Outcome);
        Assert.InRange(calls, 1, 4096);
        Assert.True(IterationTests.Loop(report).Iteration!.Started < 65);
    }
}
