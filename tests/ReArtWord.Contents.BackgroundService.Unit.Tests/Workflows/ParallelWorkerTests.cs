using System.Collections.Concurrent;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Control;
using ReArtWord.Contents.BackgroundService.Nodes.Control.Iteration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>並列反復は最初の非同期待ちだけに依存せず、同期的な処理も指定枠で並走します。</summary>
public sealed class ParallelWorkerTests
{
    /// <summary>同期処理の先行要素が終了する前に、二つ目の要素も実際に開始します。</summary>
    /// <returns>非同期I/Oを持たないボディの並走と入力順の結果です。</returns>
    [Fact]
    public async Task SynchronousBodiesCanEnterBothWorkersBeforeEitherFinishes()
    {
        Observation observed = await ObserveAsync("[1,2]", parallel: true, BlockingCheckpoint.Guard).ConfigureAwait(true);
        Assert.True(observed.BothInputsOverlapped, observed.Describe());
        Assert.Equal("[1,2]", IterationTests.Collected(observed.Report).Json.GetRawText());
    }

    /// <summary>逐次反復では最終結果が同じでも、先頭の処理を止めたまま次の処理には入れません。</summary>
    /// <returns>解放後の二件目を並走に数えないことの確認です。</returns>
    [Fact]
    public async Task SequentialBodiesOnlyReachTheSecondInputAfterReleaseAsync()
    {
        // 先頭の開始を確認した時点で、逐次反復の次の要素はまだ開始できません。
        Observation observed = await ObserveAsync("[1,2]", parallel: false, TimeSpan.Zero).ConfigureAwait(true);
        Assert.False(observed.BothInputsOverlapped);
        Assert.Equal([1], observed.BeforeRelease);
        Assert.Equal([1, 2], observed.Received);
        Assert.Equal(EOutcome.Succeeded, observed.Report.Outcome);
    }

    /// <summary>開始前の終了、入力の欠落、重複、解放後の余分な呼び出しを区別します。</summary>
    /// <returns>解放前と終了後の両方で入力を照合した結果です。</returns>
    [Theory]
    [InlineData("[]", 0, 0)]
    [InlineData("[1]", 1, 1)]
    [InlineData("[1,1]", 2, 2)]
    [InlineData("[1,2,2]", 2, 3)]
    public async Task MissingOrRepeatedInputsDoNotProveOverlapAsync(string input, int held, int total)
    {
        TimeSpan wait = held < 2 ? TimeSpan.Zero
                                 : BlockingCheckpoint.Guard;
        Observation observed = await ObserveAsync(input, parallel: true, wait).ConfigureAwait(true);
        Assert.False(observed.BothInputsOverlapped);
        Assert.Equal(held, observed.BeforeRelease.Length);
        Assert.Equal(total, observed.Received.Length);
        Assert.Equal(EOutcome.Succeeded, observed.Report.Outcome);
        if (held == 0)
        {
            Assert.Equal(TaskStatus.RanToCompletion, observed.State);
        }
    }

    /// <summary>最初の要素の開始を待ってから、解放せずに別の要素が開始するかを調べます。</summary>
    /// <returns>解放前の状態と、開始した処理をすべて回収した結果です。</returns>
    private static async Task<Observation> ObserveAsync(string input, bool parallel, TimeSpan overlapLimit)
    {
        using BlockingCheckpoint checkpoint = new();
        using ManualResetEvent both = new(false);
        ConcurrentQueue<int> received = new();
        WorkflowFixture fixture = new(new ForEachNode(parallel), new ForEachEndNode(), new SynchronousNode(context =>
        {
            received.Enqueue(context.Inputs["value"].Json.GetInt32());
            if (2 <= received.Count)
            {
                both.Set();
            }
            checkpoint.Hold();
            return NodeResult.Success(context.Inputs["value"]);
        }));

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        CompiledWorkflow plan = IterationTests.Compile(fixture, IterationTests.Definition(input, parallel));

        // 実行側が呼び出し元で同期処理を始めるように変わっても、監視側まで止めないようにします。
        Task<ExecutionReport> execution = Task.Run(() => fixture.Engine.ExecuteAsync(plan));
        (bool Started, bool Together, int[] Held, TaskStatus State) before;
        ExecutionReport report;
        try
        {
            before = await checkpoint.ObserveAsync(execution, (started, finished) =>
            {
                bool together = started && WaitHandle.WaitAny([both, finished], overlapLimit) == 0;
                return (started, together, received.ToArray(), execution.Status);
            }).ConfigureAwait(false);
        }
        finally
        {
            report = await execution.ConfigureAwait(false);
        }
        return new(before.Started, before.Together, before.Held, before.State, received.ToArray(), report);
    }

    /// <summary>解放後の呼び出しで並走の判定を変えず、余分な実行も見逃さないための記録です。</summary>
    private sealed record Observation(bool Started, bool Together, int[] BeforeRelease, TaskStatus State, int[] Received, ExecutionReport Report)
    {
        /// <summary>二つの入力が同時に処理中になり、それぞれ一回だけ成功したかどうかです。</summary>
        internal bool BothInputsOverlapped => Together && State is not (TaskStatus.RanToCompletion or TaskStatus.Faulted or TaskStatus.Canceled)
            && BeforeRelease.Order().SequenceEqual([1, 2]) && Received.Order().SequenceEqual([1, 2]) && Report.Outcome == EOutcome.Succeeded;

        /// <summary>開始待ちと二件目の待機を区別し、解放後に到着した入力も報告します。</summary>
        /// <returns>待機中の状態と最終結果です。</returns>
        internal string Describe() => $"開始確認: {Started}、並走確認: {Together}、解放前: {BeforeRelease.Length} 件 [{string.Join(", ", BeforeRelease)}]、"
            + $"実行状態: {State}、終了時: [{string.Join(", ", Received)}]、{IterationCheckpoint.Describe(Report)}";
    }

    /// <summary>ValueTaskを同期完了する通常の計算ノード相当です。</summary>
    private sealed class SynchronousNode(Func<NodeExecutionContext, NodeResult> execute) : IActionNode
    {
        /// <summary>非同期完了出力を持たない通常の値処理です。</summary>
        public NodeDescriptor Descriptor
        {
            get;
        } = NodeSupport.Describe("test.action", "sync", "test", "{}", [new("value", Required: true)], [new("value")]);

        /// <summary>試験用の設定制約はありません。</summary>
        /// <returns>追加の問題なしです。</returns>
        public IReadOnlyList<ValidationIssue> Validate(NodeDefinition definition) => [];

        /// <summary>同期実行の最中にも他のworkerが進行するかを確認します。</summary>
        /// <returns>その入力だけの結果です。</returns>
        public ValueTask<NodeResult> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken = default) => ValueTask.FromResult(execute(context));
    }
}
