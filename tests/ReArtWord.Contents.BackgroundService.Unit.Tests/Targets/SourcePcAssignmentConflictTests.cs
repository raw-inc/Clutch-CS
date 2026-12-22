using System.Text.Json;
using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterConflicts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Targets;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>再起動で分岐した内部担当を、現在の設定・参加実体から再確定します。</summary>
public sealed class SourcePcAssignmentConflictTests
{
    /// <summary>ユーザー設定の分岐や保存途中の版は、無効な入力の担当だけの競合とは区別します。</summary>
    /// <returns>理由を表示し、元の二候補と未確定の保存を変更しないことの確認です。</returns>
    [Theory]
    [InlineData("selection", "source.inactiveSelection")]
    [InlineData("evidence", "source.inactiveSelection")]
    [InlineData("activation", "source.inactiveWorkflow")]
    [InlineData("write", "source.inactivePending")]
    public async Task InactiveAssignmentNeedsUnambiguousEvidenceAsync(string mode, string reason)
    {
        using MediaTestFiles files = new();
        SqliteRepository repository = new(Path.Combine(files.Root, "local.db"));
        PeerCluster peer = new(new ClusterOptions(Guid.NewGuid().ToString("N"), "local", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 100, true, files.Root), repository) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync();
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowDefinition definition = new("inactive", "Disabled", [
            new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["host"]}""")),
            new("timer", "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true),
        ], [new("pc", "value", "timer", PcSelectionPorts.Execution)], Enabled: false);
        WorkflowCompiler compiler = new(registry);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(compiler.Compile(definition).Workflow);
        WorkflowStore workflows = new(repository, peer, compiler) { GetEffective = _ => plan };
        using ClusterConfigurationStore operational = new(repository, peer);
        using ClusterConflictService conflicts = new(repository, peer, workflows, operational, registry);
        PeerInfo member = Assert.Single(peer.GetPeers());
        string scope = SourcePcAssignments.ScopePrefix + definition.Id;
        string selection = "selection", write = "write", evidence = "evidence";
        for (int index = 0; index < 2; index++)
        {
            SqliteRepository fork = new(Path.Combine(files.Root, Guid.NewGuid().ToString("N") + ".db"));
            string choice = plan.PcSelectionRevisions!["timer"];
            if (index == 1 && string.Equals(mode, selection, StringComparison.Ordinal))
            {
                choice = ContractJson.Hash("different-condition");
            }
            SourcePcAssignment candidate = new(Guid.NewGuid(), definition.Id, "timer", choice, [member], new(member.LastSeen, ["host"], []), [member]);
            if (string.Equals(mode, evidence, StringComparison.Ordinal))
            {
                candidate = candidate with { ConfirmedPeers = [] };
            }
            Assert.Equal(EOutcome.Succeeded, (await fork.ApplyBatchAsync(candidate.OperationId, [new(scope, "timer", null, NodeValue.FromObject(candidate))])).Outcome);
            await repository.ImportAsync(await fork.ExportAsync());
        }

        NodeValue value = NodeValue.FromObject(ClusterConflictTests.Stored(definition with { Enabled = mode is "activation" }));
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(), [new("workflow.activation", definition.Id, null, value)])).Outcome);
        if (string.Equals(mode, write, StringComparison.Ordinal))
        {
            await repository.PrepareAsync(Guid.NewGuid(), [new("workflows", definition.Id, null, value)]);
        }
        string[] versions = (await repository.GetConflictsAsync(scope)).Select(entry => entry.Version).Order().ToArray();
        Assert.Equal(2, versions.Length);
        await conflicts.ReconcileAsync();
        Assert.Equal(reason, Assert.Single(await conflicts.GetAsync()).AssignmentHold);
        Assert.Equal(versions, (await repository.GetConflictsAsync(scope)).Select(entry => entry.Version).Order());
        Assert.Equal(mode is "write", await repository.HasPendingWriteAsync("workflows", definition.Id));
    }

    /// <summary>旧実体同士の競合でも、Coordinatorが全候補を包含する新しい担当を保存します。</summary>
    /// <returns>競合の終了、現在実体の選択、再読での不要な再保存防止です。</returns>
    [Fact]
    public async Task CurrentCoordinatorRecomputesConflictedDerivedAssignmentsAsync()
    {
        using MediaTestFiles files = new();
        SqliteRepository repository = new(Path.Combine(files.Root, "local.db"));
        SqliteRepository branch = new(Path.Combine(files.Root, "branch.db"));
        PeerCluster peer = new(new ClusterOptions(Guid.NewGuid().ToString("N"), "local", "host-local", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 100, true, files.Root), repository) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using ConfiguredAsyncDisposable peerLifetime = peer.ConfigureAwait(true);
        peer.SetConflictReadinessCheck(_ => ValueTask.FromResult(true));
        await peer.StartAsync();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowEngine engine = new(registry, peer, peer);
        SourceSupervisor sources = new(registry, peer, engine, new(peer));
        await using ConfiguredAsyncDisposable sourceLifetime = sources.ConfigureAwait(true);
        WorkflowDefinition definition = new("conflicted-assignment", "Assignment", [
            new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["host-local"]}""")),
            new("timer", "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}""")),
        ], [new("pc", "value", "timer", PcSelectionPorts.Execution)], Enabled: true);
        CompilationResult compiled = new WorkflowCompiler(registry).Compile(definition);
        Assert.Empty(compiled.Issues);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(compiled.Workflow);
        await sources.ApplyAsync(plan, timeout.Token);
        PeerInfo[] members = peer.GetPeers().ToArray();
        TargetResolution selected = new PcSelectionResolver(members, new Dictionary<string, ResourceSample>(StringComparer.Ordinal), DateTimeOffset.UtcNow, peer.LocalInstanceId)
            .Resolve(plan.PcSelections!["timer"], EPcExecutionMode.One);
        string scope = SourcePcAssignments.ScopePrefix + definition.Id;
        foreach (SqliteRepository target in new[] { repository, branch })
        {
            SourcePcAssignment old = new(Guid.NewGuid(), definition.Id, "timer", plan.PcSelectionRevisions!["timer"],
                [members[0] with { InstanceId = Guid.NewGuid() }], selected.Selection!, members);
            Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(old.OperationId, [new(scope, "timer", null, NodeValue.FromObject(old))], timeout.Token)).Outcome);
        }
        Assert.False(await repository.ImportAsync(await branch.ExportAsync(timeout.Token), timeout.Token));
        SourcePcAssignments assignments = new(peer, repository, sources, registry, static () => new Dictionary<string, ResourceSample>(StringComparer.Ordinal));
        await assignments.RefreshAsync(timeout.Token);
        Assert.Empty(await repository.GetConflictsAsync(scope, timeout.Token));
        DurableEntry current = Assert.IsType<DurableEntry>(await repository.ReadAsync(scope, "timer", timeout.Token));
        SourcePcAssignment actual = current.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
        Assert.Equal(peer.LocalInstanceId, Assert.Single(actual.Targets).InstanceId);
        Assert.Equal(2, current.MergedVersions!.Count);
        await assignments.RefreshAsync(timeout.Token);
        Assert.Equal(current.Version, (await repository.ReadAsync(scope, "timer", timeout.Token))!.Version);
        Assert.Empty(await repository.GetConflictsAsync("workflows", timeout.Token));
    }
}
