using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>別の Peer 上での実行と、定義の変更が保存先と稼働中の配置に与える影響を検証します。</summary>
public sealed class CustomNodeProcessTests
{
    /// <summary>保存だけでは実行コードを変更せず、有効化時に補助ファイルも一緒に入れ替えます。</summary>
    /// <returns>二つの実プロセスと子プロセスを使った検証です。</returns>
    [Fact]
    public async Task PlacementOnRemotePeerUsesOnlyActivatedFilesAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, priority: 10);
        CorePeer second = new(cluster, "b", port, false);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        await ReadyAsync(first).ConfigureAwait(true);
        CustomNodeProject project = await ProjectAsync(first, 2).ConfigureAwait(true);
        WorkflowDefinition definition = project.Document("light", "Light");
        WorkflowSaveResult initial = await first.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, initial.Activation.Outcome);
        string type = CustomNodeProject.CallType(definition.Id);
        await CorePeer.WaitAsync(async token => (await second.GetAsync<NodeDescriptor[]>("catalog", token).ConfigureAwait(true))
            .Any(node => string.Equals(node.Type, type, StringComparison.Ordinal))).ConfigureAwait(true);

        NodeDefinition call = new("lamp", type, JsonSerializer.SerializeToElement(new { }), new Dictionary<string, NodeValue>(StringComparer.Ordinal)
        {
            [ScriptInputPorts.Name("level")] = NodeValue.FromObject(3),
        }, new(EExecutionScope.One, ["b"]));
        WorkflowDefinition consumer = new("show", "Stage", [call], []);
        WorkflowSaveResult saved = await first.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), consumer, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        await AssertValueAsync(first, saved.Revision!, 6).ConfigureAwait(true);

        CustomNodeProject edited = await ProjectAsync(first, 4).ConfigureAwait(true);
        WorkflowSaveResult pending = await first.PostAsync<WorkflowSaveResult>("workflows.save",
            new WorkflowSaveRequest(Guid.NewGuid(), edited.Document("light", "Light"), initial.Revision, EActivationPolicy.Explicit)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, pending.Saved.Outcome);
        Assert.Equal(EOutcome.NotExecuted, pending.Activation.Outcome);
        await AssertValueAsync(first, saved.Revision!, 6).ConfigureAwait(true);
        ConfigurationPhaseResult applied = await first.PostAsync<ConfigurationPhaseResult>("workflows.activate", new ActivationRequest(Guid.NewGuid(), "light", pending.Revision!)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, applied.Outcome);
        await AssertValueAsync(first, saved.Revision!, 12).ConfigureAwait(true);

        WorkflowDefinition incompatible = (edited with { ConnectionOnly = ["level"] }).Document("light", "Light");
        WorkflowSaveResult rejected = await first.PostAsync<WorkflowSaveResult>("workflows.save",
            new WorkflowSaveRequest(Guid.NewGuid(), incompatible, pending.Revision)).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, rejected.Saved.Outcome);
        ValidationIssue issue = Assert.Single(rejected.Validation);
        Assert.Equal("lamp", issue.NodeId);
        Assert.Equal("level", issue.Path);
        Assert.Contains("show", issue.Message, StringComparison.Ordinal);
        WorkflowDeleteResult deleted = await first.PostAsync<WorkflowDeleteResult>("workflows.delete",
            new WorkflowDeleteRequest(Guid.NewGuid(), "light", pending.Revision!)).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, deleted.Deleted.Outcome);
        Assert.Contains("lamp", deleted.Deleted.Reason, StringComparison.Ordinal);
        await AssertValueAsync(first, saved.Revision!, 12).ConfigureAwait(true);
    }

    /// <summary>公開端子と入口のコードを維持し、補助ファイルの処理だけを変更します。</summary>
    /// <returns>実行環境で解析した定義です。</returns>
    private static async Task<CustomNodeProject> ProjectAsync(CorePeer peer, int gain, CancellationToken cancellationToken = default)
    {
        ScriptAnalysisRequest source = new("csharp", "public static int Run(int level) => Dimmer.Scale(level);",
            Files: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Lighting/Dimmer.cs"] = FormattableString.Invariant($"static class Dimmer {{ public static int Scale(int value) => value * {gain}; }}"),
            });

        ScriptAnalysis report = await peer.GetAsync<ScriptAnalysis>("scripts.analyze", source, cancellationToken).ConfigureAwait(true);
        Assert.Empty(report.Diagnostics);
        return new(source, "Lighting", [], report);
    }

    /// <summary>配置先と処理結果を照合します。</summary>
    /// <returns>実行完了の確認です。</returns>
    private static async Task AssertValueAsync(CorePeer peer, string revision, int expected, CancellationToken cancellationToken = default)
    {
        WorkflowRunStatus result = await RunAsync(peer, "show", revision, cancellationToken).ConfigureAwait(true);
        Assert.True(result.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(result));
        TargetNodeResult target = Assert.Single(Assert.Single(result.Report!.Nodes).Targets);
        Assert.Equal("b", target.PeerId);
        Assert.Equal(expected, target.Result.Outputs["value"].Json.GetInt32());
    }

    /// <summary>元の一回だけを照会して完了を待ちます。</summary>
    /// <returns>再開始を伴わない実行結果です。</returns>
    private static async Task<WorkflowRunStatus> RunAsync(CorePeer peer, string workflow, string revision, CancellationToken cancellationToken = default)
    {
        Guid id = Guid.NewGuid();
        WorkflowRunStatus status = await peer.PostAsync<WorkflowRunStatus>("runs.start", new WorkflowRunRequest(id, workflow, revision), cancellationToken).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
        {
            status = await peer.GetAsync<WorkflowRunStatus>("runs.read", id.ToString("D"), token).ConfigureAwait(true);
            return !status.Running;
        }, cancellationToken).ConfigureAwait(true);
        return status;
    }

    /// <summary>二つの実体が通常参加するまで待ちます。</summary>
    /// <returns>通信と同期の確認です。</returns>
    private static Task ReadyAsync(CorePeer peer) => CorePeer.WaitAsync(async token => (await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(true))
        .GetProperty("peers").EnumerateArray().Count(item => string.Equals(item.GetProperty("status").GetString(), "ready", StringComparison.Ordinal)) == 2);
}
