using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>選出元 A、受付 B、外部に作用する C・D を分け、途中まで処理した入力を再送せずに確認します。</summary>
public sealed class TargetHandoffTests(ITestOutputHelper output)
{
    /// <summary>選出だけが変わっても、受付 B と実行先 C が生きていれば同じ待受で処理を続けます。</summary>
    /// <returns>B と C を別々に再起動し、古い実体を参照せずに新規処理が完了することを確認します。</returns>
    [Fact]
    public async Task SeparateReceiverAndExecutorSurviveCoordinatorLossAsync()
    {
        FailoverCluster cluster = new(output, "abc");
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverProbe probe = new(cluster);
        await cluster.StartAsync("abc");
        await cluster.JoinAsync();
        await probe.InstallAsync("b", "c");
        SourceExecutionInfo before = await probe.OwnerAsync("b", "b");
        await probe.SendAsync(before, "first", "c");
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        Assert.Equal(before.Id, (await probe.OwnerAsync("b", "b")).Id);
        await probe.SendAsync(before, "second", "c");
        await cluster.StartAsync("a");
        await cluster.JoinAsync();
        await cluster.StopAsync("b");
        await cluster.SurvivorsAsync();
        await cluster.StartAsync("b");
        await cluster.JoinAsync();
        SourceExecutionInfo current = await probe.OwnerAsync("b", "b");
        Assert.NotEqual(before.Id, current.Id);
        await probe.SendAsync(current, "receiver-restarted", "c");
        await cluster.StopAsync("c");
        await cluster.SurvivorsAsync();
        FailoverState independent = await FailoverState.WriteAsync(cluster, "b", "independent", 1);
        await cluster.StartAsync("c");
        await cluster.JoinAsync();
        await independent.CheckAsync(cluster);
        Assert.Equal(current.Id, (await probe.OwnerAsync("b", "b")).Id);
        await probe.SendAsync(current, "target-restarted", "c");
        await probe.VerifyAsync();
    }

    /// <summary>未開始の実行先と、外部作用の後で応答する前に終了した実行先では扱いが異なります。</summary>
    /// <returns>3台では C、4台では D に障害を入れ、ほかの処理の成功と区別します。</returns>
    [Theory]
    [InlineData("abc", "c", false, true)]
    [InlineData("abc", "c", true, false)]
    [InlineData("abcd", "d", false, true)]
    [InlineData("abcd", "d", false, false)]
    [InlineData("abcd", "d", true, true)]
    [InlineData("abcd", "d", true, false)]
    public async Task PartialDeliveryIsNotReplayedAsync(string members, string affected, bool applied, bool ownerFirst)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(affected);
        bool two = members.Length == 4;
        FailoverCluster cluster = new(output, members);
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverProbe control = new(cluster);
        using FailoverDispatch dispatch = new(cluster);
        await cluster.StartAsync(members);
        await cluster.JoinAsync();
        string independent = two ? "c"
                                 : "b";
        await control.InstallAsync("b", independent);
        SourceExecutionInfo listener = await control.OwnerAsync("b", "b");
        string? requireAvailable = null;
        if (!applied)
        {
            requireAvailable = affected;
        }
        await dispatch.InstallAsync(two, requireAvailable: requireAvailable);
        await DeliverAsync(dispatch, two, "baseline");
        if (!applied)
        {
            await cluster.StopAsync(affected);
            await cluster.SurvivorsAsync();
        }
        await dispatch.SendAsync("partial");
        if (two)
        {
            await dispatch.AcceptAsync("c", "partial");
            await dispatch.ReplyAsync("c", "partial");
        }
        ExecutionReport? partial = null;
        if (applied)
        {
            await dispatch.AcceptAsync(affected, "partial");
            await control.SendAsync(listener, "during-partial", independent);
            await cluster.StopAsync(affected);
            dispatch.Drop(affected);
        }
        else
        {
            // A の停止が配送の失敗原因にならないよう、交代前に未実行の確定まで確認します。
            partial = await dispatch.CompleteAsync("partial");
            AssertTarget(partial, affected, EOutcome.NotExecuted);
        }
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        Assert.Equal(listener.Id, (await control.OwnerAsync("b", "b")).Id);
        await control.SendAsync(listener, "independent", independent);
        if (partial is null)
        {
            partial = await dispatch.CompleteAsync("partial");
            AssertTarget(partial, affected, EOutcome.Unknown);
        }
        if (two)
        {
            AssertTarget(partial, "c", EOutcome.Succeeded);
        }
        await cluster.StartAsync(ownerFirst ? "a"
                                            : affected);
        await cluster.SurvivorsAsync();
        await cluster.StartAsync(ownerFirst ? affected
                                            : "a");
        await cluster.JoinAsync();
        await DeliverAsync(dispatch, two, "after");
        await FailoverState.CheckMaintenanceAsync(cluster);
        string[] complete = ["baseline", "partial", "after"];
        string[] interrupted = applied ? complete
                                       : ["baseline", "after"];
        if (two)
        {
            await dispatch.VerifyAsync(partial, complete, interrupted);
        }
        else
        {
            await dispatch.VerifyAsync(partial, interrupted, []);
        }
        await control.VerifyAsync();

        // 全体の誤集計があっても、再参加後の出力と元の結果の保持まで検査してから報告します。
        Assert.NotEqual(EOutcome.Succeeded, partial.Outcome);
    }

    /// <summary>各実行先の処理が済み、B に完了結果があるのに呼出元が最終応答を失った場合を確認します。</summary>
    /// <returns>交代後の同じ ID による照会と再送で、元の結果を取得し外部作用を増やさない確認です。</returns>
    [Theory]
    [InlineData("abc")]
    [InlineData("abcd")]
    public async Task LostFinalReplyIsRecoveredByOriginalOperationAsync(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        bool two = members.Length == 4;
        FailoverCluster cluster = new(output, members);
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverDispatch dispatch = new(cluster);
        using FailoverProbe control = new(cluster);
        await cluster.StartAsync(members);
        await cluster.JoinAsync();
        await control.InstallAsync("b");
        SourceExecutionInfo before = await control.OwnerAsync("b", "b");
        await dispatch.InstallAsync(two, manual: true);
        WorkflowRunRequest request = dispatch.Request("confirmed");
        WorkflowRunStatus start = await cluster["b"].PostAsync<WorkflowRunStatus>("runs.start", request);
        Assert.Equal(request.OperationId, start.OperationId);
        Assert.True(start.Running, start.Reason);
        await dispatch.AcceptAsync("c", "confirmed");
        await dispatch.ReplyAsync("c", "confirmed");
        if (two)
        {
            await dispatch.AcceptAsync("d", "confirmed");
            await dispatch.ReplyAsync("d", "confirmed");
        }

        // 呼出元には確定応答を渡さず、障害注入側にのみ、照合用の指紋を残します。
        string? lost = null;
        await cluster.UntilAsync("completion at b", async token =>
        {
            WorkflowRunStatus reply = await cluster["b"].GetAsync<WorkflowRunStatus>("runs.read", request.OperationId.ToString("D"), token).ConfigureAwait(false);
            if (reply.Running)
            {
                return false;
            }
            Assert.Equal(EOutcome.Succeeded, reply.Outcome);
            lost = ContractJson.Hash(Assert.IsType<ExecutionReport>(reply.Report));
            return true;
        });

        cluster.Trace(new { lostReply = request.OperationId, lost });
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        Assert.Equal(before.Id, (await control.OwnerAsync("b", "b")).Id);
        WorkflowRunStatus known = await cluster["b"].GetAsync<WorkflowRunStatus>("runs.read", request.OperationId.ToString("D"));
        Assert.Equal(lost, ContractJson.Hash(known.Report));
        AssertTarget(known.Report!, "c", EOutcome.Succeeded);
        if (two)
        {
            AssertTarget(known.Report!, "d", EOutcome.Succeeded);
        }
        await cluster.StartAsync("a");
        await cluster.JoinAsync();
        await FailoverState.CheckMaintenanceAsync(cluster);
        WorkflowRunStatus replay = await cluster["b"].PostAsync<WorkflowRunStatus>("runs.start", request);
        Assert.Equal(start.OperationId, replay.OperationId);
        Assert.False(replay.Running);
        Assert.Equal(lost, ContractJson.Hash(replay.Report));
        await control.SendAsync(before, "after-recovery", "b");
        string[] secondary = [];
        if (two)
        {
            secondary = ["confirmed"];
        }
        await dispatch.VerifyAsync(known.Report!, ["confirmed"], secondary);
        await control.VerifyAsync();
    }

    /// <summary>単一対象の選択後に A が停止しても C の処理が D へ振り替えられないことを確認します。</summary>
    /// <returns>元の入力は一回、次の入力だけが C の不在時に D で実行されます。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedEffectDoesNotMoveToTheOtherCandidateAsync(bool replyAfterRejoin)
    {
        FailoverCluster cluster = new(output, "abcd");
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverDispatch dispatch = new(cluster);
        await cluster.StartAsync("abcd");
        await cluster.JoinAsync();
        await dispatch.InstallAsync(false, any: true);
        await dispatch.SendAsync("selected");
        await dispatch.AcceptAsync("c", "selected");
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        if (replyAfterRejoin)
        {
            await cluster.StartAsync("a");
            await cluster.JoinAsync();
        }
        await dispatch.ReplyAsync("c", "selected");
        ExecutionReport confirmed = await dispatch.CompleteAsync("selected");
        AssertTarget(confirmed, "c", EOutcome.Succeeded);
        await cluster.StopAsync("c");
        await cluster.SurvivorsAsync();
        await dispatch.SendAsync("next");
        await dispatch.AcceptAsync("d", "next");
        await dispatch.ReplyAsync("d", "next");
        ExecutionReport next = await dispatch.CompleteAsync("next");
        Assert.NotEqual(confirmed.Id, next.Id);
        Assert.Equal("d", Assert.Single(next.Nodes.Single(node => node.NodeId is "c").Targets).PeerId);
        Assert.Equal(EOutcome.Succeeded, next.Outcome);
        if (!replyAfterRejoin)
        {
            await cluster.StartAsync("a");
        }
        await cluster.StartAsync("c");
        await cluster.JoinAsync();
        await FailoverState.CheckMaintenanceAsync(cluster);
        await dispatch.VerifyAsync(confirmed, ["selected"], ["next"]);
    }

    /// <summary>各実行先の外部出力、応答、保存結果の成立を確認してから次の入力へ進みます。</summary>
    /// <returns>正常入力の実行履歴です。</returns>
    private static async Task<ExecutionReport> DeliverAsync(FailoverDispatch dispatch, bool two, string text)
    {
        await dispatch.SendAsync(text).ConfigureAwait(false);
        await dispatch.AcceptAsync("c", text).ConfigureAwait(false);
        await dispatch.ReplyAsync("c", text).ConfigureAwait(false);
        if (two)
        {
            await dispatch.AcceptAsync("d", text).ConfigureAwait(false);
            await dispatch.ReplyAsync("d", text).ConfigureAwait(false);
        }
        ExecutionReport report = await dispatch.CompleteAsync(text).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        AssertTarget(report, "c", EOutcome.Succeeded);
        if (two)
        {
            AssertTarget(report, "d", EOutcome.Succeeded);
        }
        return report;
    }

    /// <summary>全体の成否だけでなく、対象別の処理結果と未完了の理由を照合します。</summary>
    private static void AssertTarget(ExecutionReport report, string id, EOutcome expected)
    {
        NodeExecutionReport node = Assert.Single(report.Nodes, item => string.Equals(item.NodeId, id, StringComparison.Ordinal));
        TargetNodeResult result = Assert.Single(node.Targets);
        Assert.Equal(expected, result.Result.Outcome);
        if (expected == EOutcome.NotExecuted)
        {
            Assert.Empty(result.PeerId);
            Assert.Equal("target.unavailable", result.Result.ReasonCode);
            return;
        }
        Assert.Equal(id, result.PeerId);
        if (expected != EOutcome.Succeeded)
        {
            Assert.False(string.IsNullOrEmpty(result.Result.ReasonCode));
        }
    }
}
