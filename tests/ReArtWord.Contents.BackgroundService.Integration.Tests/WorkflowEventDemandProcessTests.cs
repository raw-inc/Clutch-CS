using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.History;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Observability;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>購読のないクラスタで実行を継続し、購読側の再参加後も最初の一件を配信します。</summary>
public sealed class WorkflowEventDemandProcessTests(ITestOutputHelper output)
{
    /// <summary>送信を省いても実行履歴を失わず、購読後は同じ発行元から届くことを確認します。</summary>
    /// <returns>実プロセス間での送信抑制・購読・再起動・再購読の確認です。</returns>
    [Fact]
    public async Task RemoteHookGetsTheFirstEventAfterIdleAndAfterRestartAsync()
    {
        FailoverCluster cluster = new(output, "ab");
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync("ab").ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        CorePeer sender = cluster["a"], receiver = cluster["b"];
        TargetDefinition source = new(EExecutionScope.One, ["a"]);
        WorkflowDefinition producer = new("emit", "Publish", [
            new("log", "control.log", JsonSerializer.SerializeToElement(new { message = "marker", level = "WARN" }), Target: source)], []);
        await SaveAsync(sender, producer).ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);

        // 各回に別の実行 ID を使います。過去の履歴や起動時の通知だけで抑制を確認したことにしません。
        await cluster.UntilAsync("no listeners", async token =>
        {
            WorkflowEventStatistics before = await StatisticsAsync(sender, token).ConfigureAwait(false);
            Guid id = await EmitAsync(sender, token).ConfigureAwait(false);
            WorkflowEventStatistics after = await StatisticsAsync(sender, token).ConfigureAwait(false);
            Assert.Equal(before.DroppedDeliveries, after.DroppedDeliveries);
            if (before.Suppressed == after.Suppressed)
            {
                return false;
            }
            await cluster.UntilAsync("recorded while idle", async read =>
            {
                ExecutionHistoryPage page = await sender.GetAsync<ExecutionHistoryPage>("executions.list", read).ConfigureAwait(false);
                return page.Entries.Any(item => item.Report?.Id == id && item.Report.Outcome == EOutcome.Succeeded);
            }, token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(true);

        TargetDefinition remote = new(EExecutionScope.One, ["b"]);
        WorkflowDefinition hook = new("observe", "Observe", [
            new("hook", "control.hook", JsonSerializer.SerializeToElement(new { name = "workflow.completed", peer = "a", workflow = "emit" }),
                Target: remote, StartOnLoad: true),
            new("sink", "control.pass", JsonSerializer.SerializeToElement(new { }), Target: remote)],
            [new("hook", "event", "sink", "value")], Enabled: true);
        await SaveAsync(sender, hook).ConfigureAwait(true);
        await ConfirmFirstAsync(cluster, sender, receiver).ConfigureAwait(true);
        Guid previous = cluster.Instance("b");
        await cluster.StopAsync("b").ConfigureAwait(true);
        await cluster.StartAsync("b").ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        Assert.NotEqual(previous, cluster.Instance("b"));
        await ConfirmFirstAsync(cluster, sender, receiver).ConfigureAwait(true);
    }

    /// <summary>待受の確認直後に一度だけ送信し、同じ要求を受けた後続を照合します。</summary>
    /// <returns>履歴に残った今回の受信事象です。</returns>
    private static async Task ConfirmFirstAsync(FailoverCluster cluster, CorePeer sender, CorePeer receiver)
    {
        await cluster.UntilAsync("hook listening", async token =>
        {
            JsonElement state = await receiver.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            return state.GetProperty("sources").EnumerateArray().Any(item => item.GetProperty("nodeId").GetString() is "hook"
                && item.GetProperty("status").GetProperty("state").GetString() is "listening");
        }).ConfigureAwait(true);
        Guid id = await EmitAsync(sender).ConfigureAwait(true);
        await cluster.UntilAsync("first event after listening", async token =>
        {
            ExecutionHistoryPage history = await receiver.GetAsync<ExecutionHistoryPage>("executions.list", token).ConfigureAwait(false);
            WorkflowEvent[] events = history.Entries.Where(item => item.Report?.WorkflowId is "observe")
                .SelectMany(item => item.Report!.Nodes).Where(node => node.NodeId is "sink").SelectMany(node => node.Targets)
                .Where(target => target.Result.Outcome == EOutcome.Succeeded && target.Result.Outputs.ContainsKey("value"))
                .Select(target => target.Result.Outputs["value"].Json.Deserialize<WorkflowEvent>(ContractJson.Options)!)
                .Where(item => item.CausationId == id).ToArray();
            Assert.InRange(events.Length, 0, 1);
            return events.Length == 1 && events[0].PeerInstanceId == cluster.Instance("a");
        }).ConfigureAwait(true);
    }

    /// <summary>試験用のワークフローを一度だけ保存します。</summary>
    /// <returns>有効化の確認です。</returns>
    private static async Task SaveAsync(CorePeer peer, WorkflowDefinition workflow)
    {
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), workflow, null)).ConfigureAwait(false);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
    }

    /// <summary>通知とは独立に元の処理の完了を確認します。</summary>
    /// <returns>実際に完了した要求の ID です。</returns>
    private static async Task<Guid> EmitAsync(CorePeer peer, CancellationToken cancellationToken = default)
    {
        WorkflowRunRequest request = new(Guid.NewGuid(), "emit");
        WorkflowRunStatus run = await peer.PostAsync<WorkflowRunStatus>("runs.start", request, cancellationToken).ConfigureAwait(false);
        Assert.True(run.Running || run.Outcome == EOutcome.Succeeded, run.Reason);
        await CorePeer.WaitAsync(async token =>
        {
            run = await peer.GetAsync<WorkflowRunStatus>("runs.read", request.OperationId.ToString("D"), token).ConfigureAwait(false);
            return !run.Running;
        }, cancellationToken).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, run.Outcome);
        return Assert.IsType<ExecutionReport>(run.Report).Id;
    }

    /// <summary>配信失敗と意図した省略を区別します。</summary>
    /// <returns>現在の送信側の観測値です。</returns>
    private static async Task<WorkflowEventStatistics> StatisticsAsync(CorePeer peer, CancellationToken cancellationToken = default)
        => (await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false)).GetProperty("events").Deserialize<WorkflowEventStatistics>(ContractJson.Options)!;
}
