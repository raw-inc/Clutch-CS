using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Observability;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>担当の照合結果と、この Peer の待ち受けの実状態を区別します。</summary>
public sealed class AutomaticSourceDiagnosticsTests
{
    /// <summary>担当の確定だけでは復旧とせず、他の PC での受信開始も推測しません。</summary>
    /// <returns>問題の発生、理由の変化、復旧がそれぞれ一回だけ記録されたことの確認です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolutionRequiresListeningOnlyForTheLocalTargetAsync(bool local)
    {
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowFixture.TestPeers peers = new();
        PeerInfo candidate = Assert.Single(peers.GetPeers());
        if (!local)
        {
            candidate = candidate with { PeerId = "b", HostId = "host-b", InstanceId = Guid.NewGuid() };
            peers.Others = [candidate];
        }
        WorkflowEngine engine = new(registry, peers, new WorkflowFixture.TestDispatcher());
        RecordingWorkflowLog log = new();
        SourceSupervisor sources = new(registry, peers, engine, new(peers), log: log);
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        CompiledWorkflow plan = Compile(registry, candidate.HostId, true);
        await sources.ApplyAsync(plan).ConfigureAwait(true);
        SourceAssignmentCheck pending = new(plan, plan.FindNode("timer")!, null, "source.pcUnavailable");
        await sources.UpdateAutomaticSourceProblemsAsync([pending]).ConfigureAwait(true);
        Assert.Equal("source.pcUnavailable", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
        SourcePcAssignment assignment = new(Guid.NewGuid(), "wf", "timer", plan.PcSelectionRevisions!["timer"],
            [candidate], new(DateTimeOffset.UtcNow, [candidate.HostId], []), peers.GetPeers());
        SourceAssignmentCheck confirmed = pending with { Assignment = assignment, ReasonCode = null };
        engine.Targets.SourceTargets = (_, _) => new(EExecutionScope.One, assignment.Targets);
        await sources.UpdateAutomaticSourceProblemsAsync([confirmed]).ConfigureAwait(true);
        if (local)
        {
            Assert.Equal("source.awaitingListener", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
            Assert.DoesNotContain(log.Entries, entry => entry.Level is "INFO");
        }
        await sources.ReconcileAsync().ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync([confirmed]).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync([confirmed]).ConfigureAwait(true);
        Assert.Empty(sources.AutomaticSourceProblems);
        string code = Assert.Single(log.Entries, entry => entry.Level is "INFO").Data!.Json.GetProperty("reasonCode").GetString()!;
        if (!local)
        {
            Assert.Equal("source.assignedElsewhere", code);
            Assert.Empty(sources.GetSources());
            return;
        }
        Assert.Equal("source.listeningResumed", code);
        Assert.Equal(ESourceState.Listening, Assert.Single(sources.GetSources()).Status.State);

        // 明示停止後に担当を見失っても、待ち受けを再開したり障害として扱ったりしません。
        Assert.Equal(EOutcome.Succeeded, (await sources.StopAsync("wf", "timer").ConfigureAwait(true)).Outcome);
        engine.Targets.SourceTargets = (_, _) => null;
        int records = log.Entries.Count;
        await sources.ReconcileAsync().ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync([pending]).ConfigureAwait(true);
        Assert.Empty(sources.AutomaticSourceProblems);
        Assert.Equal(records, log.Entries.Count);
        Assert.Equal(ESourceState.Completed, Assert.Single(sources.GetSources()).Status.State);
    }

    /// <summary>担当の変更を最初の照合で確認できても、後任の受信開始までは引き継ぎ中と表示します。</summary>
    /// <returns>担当未確定の警告を経ずに、受信継続と終了を一度ずつ記録することの確認です。</returns>
    [Fact]
    public async Task DirectReassignmentStillReportsOverlapAsync()
    {
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowFixture.TestPeers peers = new();
        PeerInfo local = Assert.Single(peers.GetPeers());
        PeerInfo next = local with { PeerId = "b", HostId = "host-b", InstanceId = Guid.NewGuid() };
        peers.Others = [next];
        WorkflowEngine engine = new(registry, peers, new WorkflowFixture.TestDispatcher());
        engine.Targets.SourceTargets = (_, _) => new(EExecutionScope.One, [local]);
        RecordingWorkflowLog log = new();
        SourceSupervisor sources = new(registry, peers, engine, new(peers), log: log);
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        CompiledWorkflow plan = Compile(registry, local.HostId, true, next.HostId);
        await sources.ApplyAsync(plan);
        Guid session = Assert.Single(sources.GetSources()).Id;
        SourcePcAssignment assigned = new(Guid.NewGuid(), "wf", "timer", plan.PcSelectionRevisions!["timer"],
            [next], new(DateTimeOffset.UtcNow, [next.HostId], []), peers.GetPeers());
        SourceAssignmentCheck check = new(plan, plan.FindNode("timer")!, assigned, null) { ContinuingSessionId = session };
        await sources.UpdateAutomaticSourceProblemsAsync([check]);
        await sources.UpdateAutomaticSourceProblemsAsync([check]);
        Assert.True(Assert.Single(sources.AutomaticSourceProblems).IsContinuing);
        Assert.Single(log.Entries, entry => entry.Level is "WARN");
        engine.Targets.SourceTargets = (_, _) => new(EExecutionScope.One, [next]);
        await sources.ReconcileAsync();
        await sources.UpdateAutomaticSourceProblemsAsync([check with { ContinuingSessionId = null }]);
        Assert.Empty(sources.AutomaticSourceProblems);
        Assert.Equal("source.assignedElsewhere", Assert.Single(log.Entries, entry => entry.Level is "INFO").Data!.Json.GetProperty("reasonCode").GetString());
    }

    /// <summary>同じ接続を維持したまま設定を反映した場合、旧版への照会と現在の受信を区別します。</summary>
    /// <returns>セッションが同じでも、現在の有効版にだけ受信を確認できることの検証です。</returns>
    [Fact]
    public async Task PreviousWorkflowCannotConfirmTheCurrentListenerAsync()
    {
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowFixture.TestPeers peers = new();
        WorkflowEngine engine = new(registry, peers, new WorkflowFixture.TestDispatcher());
        engine.Targets.SourceTargets = (_, _) => new(EExecutionScope.One, peers.GetPeers());
        SourceSupervisor sources = new(registry, peers, engine, new(peers));
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        CompiledWorkflow first = Compile(registry, Assert.Single(peers.GetPeers()).HostId, true);
        await sources.ApplyAsync(first);
        Guid session = Assert.Single(sources.GetSources()).Id;
        Assert.Equal(session, sources.Handoff.ListeningSession(first, first.FindNode("timer")!));
        WorkflowDefinition changed = first.Definition with { WaitForListenerAssignmentOnRejoin = true };
        CompiledWorkflow current = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(changed).Workflow);
        await sources.ApplyAsync(current);
        Assert.Null(sources.Handoff.ListeningSession(first, first.FindNode("timer")!));
        Assert.Equal(session, sources.Handoff.ListeningSession(current, current.FindNode("timer")!));
    }

    /// <summary>無効化や削除の後に古い照合結果が届いても、警告を残さず復旧とも記録しません。</summary>
    /// <returns>ログの書き込みに失敗しても診断が更新され、再試行のたびに同じログを書かないことの確認です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InactiveWorkflowClearsProblemsWithoutReportingRecoveryAsync(bool remove)
    {
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowFixture.TestPeers peers = new();
        WorkflowEngine engine = new(registry, peers, new WorkflowFixture.TestDispatcher());
        RecordingWorkflowLog log = new() { Throw = true };
        SourceSupervisor sources = new(registry, peers, engine, new(peers), log: log);
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        CompiledWorkflow plan = Compile(registry, "host-a", true);
        await sources.ApplyAsync(plan).ConfigureAwait(true);
        SourceAssignmentCheck missing = new(plan, plan.FindNode("timer")!, null, "source.assignmentCheckFailed");
        await sources.UpdateAutomaticSourceProblemsAsync([missing]).ConfigureAwait(true);
        Assert.Single(sources.AutomaticSourceProblems);
        SourceAssignmentCheck expired = missing with { ReasonCode = "source.assignmentExpired" };
        await sources.UpdateAutomaticSourceProblemsAsync([expired]).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync([expired]).ConfigureAwait(true);
        Assert.Equal("source.assignmentExpired", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
        if (remove)
        {
            await sources.RemoveAsync("wf").ConfigureAwait(true);
        }
        else
        {
            await sources.ApplyAsync(Compile(registry, "host-a", false)).ConfigureAwait(true);
        }
        await sources.UpdateAutomaticSourceProblemsAsync([expired]).ConfigureAwait(true);
        Assert.Empty(sources.AutomaticSourceProblems);
        Assert.Equal(2, log.Entries.Count);
        Assert.All(log.Entries, entry => Assert.Equal("WARN", entry.Level));
    }

    /// <summary>次の発火を待つタイマーを PC 選択経由で自動開始する定義を作ります。</summary>
    /// <returns>実際のコンパイラーが解決した待ち受けと選択条件です。</returns>
    private static CompiledWorkflow Compile(NodeRegistry registry, string host, bool enabled, string? other = null)
    {
        string[] hosts = other is null ? [host]
                                       : [host, other];
        WorkflowDefinition definition = new("wf", "Timer", [
            new("pc", PcSelectionPorts.SelectNode, System.Text.Json.JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = hosts })),
            new("timer", "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true),
        ], [new("pc", "value", "timer", PcSelectionPorts.Execution)], Enabled: enabled);
        return Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
    }
}
