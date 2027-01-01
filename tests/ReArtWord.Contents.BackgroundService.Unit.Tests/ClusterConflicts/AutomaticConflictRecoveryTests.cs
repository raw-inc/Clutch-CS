using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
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
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterConflicts;

/// <summary>分断中の二つの版を片側だけに先に取り込み、もう一方の到着後に再照合します。</summary>
[Collection("Performance")]
public sealed class AutomaticConflictRecoveryTests
{
    private static string Receiver => "receiver";

    /// <summary>片側で候補が不足している間は解消操作を作らず、同期後に一回だけ確定します。</summary>
    /// <returns>無効入力の旧担当と独立したノード編集の両方を検証します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WaitForBothCandidatesAsync(bool settings) => ExerciseAsync(settings, "fresh");

    /// <summary>更新前に版不一致で中止が確定した台帳を残し、同じ候補を再度取り込みます。</summary>
    /// <returns>元の保存結果と手動操作の再照会は最初の失敗のままです。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResumeAfterConfirmedAbortAsync(bool settings) => ExerciseAsync(settings, "aborted");

    /// <summary>参加者の入れ替わりや反映途中の定義を、前の巡回で確認した条件のまま扱いません。</summary>
    /// <returns>確認先と反映状況がそろった時点で初めて、担当を削除できることを確認します。</returns>
    [Fact]
    public Task RecheckMembersAndActivationBeforeRetiringAsync() => ExerciseAsync(false, "changed");

    /// <summary>元の確定を否定できない場合は、候補が一致しても新たに適用しません。</summary>
    /// <returns>照会を繰り返しても元の操作と両側の候補が変わらないことを確認します。</returns>
    [Theory]
    [InlineData("unknown")]
    [InlineData("committed")]
    [InlineData("participant")]
    public Task OnlyConfirmedAbortsPermitAnotherAttemptAsync(string state) => ExerciseAsync(false, state);

    /// <summary>別々の SQLite に実際の分岐を作り、固定した二台の間で複製と中止を行います。</summary>
    /// <returns>元の候補、初回の判断、同期後の両保存先を比較します。</returns>
    private static async Task ExerciseAsync(bool settings, string state, CancellationToken cancellationToken = default)
    {
        using MediaTestFiles files = new();
        SqliteRepository left = new(Path.Combine(files.Root, "a.db")), right = new(Path.Combine(files.Root, "b.db"));
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        fixture.Repositories["a"] = left;
        fixture.Repositories["b"] = right;
        await fixture.StartAsync("a", true, cancellationToken: cancellationToken).ConfigureAwait(false);
        SourceAssignmentMembership previousMembers = new(fixture.Peers["a"]);
        await fixture.StartAsync("b", cancellationToken: cancellationToken).ConfigureAwait(false);
        PeerCluster first = fixture.Peers["a"], second = fixture.Peers["b"];
        PeerInfo[] members = await ManualSafetyFixture.WaitForPairAsync(first, second, cancellationToken: cancellationToken).ConfigureAwait(false);
        await ManualSafetyFixture.WaitAsync(() => new SourceAssignmentMembership(first).CanAssign([]), cancellationToken).ConfigureAwait(false);
        WorkflowDefinition definition = Definition();
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowCompiler compiler = new(registry);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(compiler.Compile(definition).Workflow);
        WorkflowStore a = new(left, first, compiler) { GetEffective = _ => plan };
        WorkflowStore b = new(right, second, compiler) { GetEffective = _ => plan };
        using ClusterConfigurationStore operationalA = new(left, first), operationalB = new(right, second);
        using ClusterConflictService service = new(left, first, a, operationalA, registry);
        using ClusterConflictService other = new(right, second, b, operationalB, registry);

        string scope = settings ? "workflows"
                                : SourcePcAssignments.ScopePrefix + definition.Id;
        string key = settings ? definition.Id
                              : Receiver;
        string initial = settings ? scope
                                  : "workflow.activation";
        DurableReceipt common = await first.ReplicateFixedAsync(Guid.NewGuid(), [new(initial, definition.Id, null, NodeValue.FromObject(ClusterConflictTests.Stored(definition)))], members, cancellationToken).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, common.Outcome);
        await ForkAsync(left, scope, key, plan, members.Single(peer => string.Equals(peer.PeerId, "a", StringComparison.Ordinal)), settings, 0, cancellationToken).ConfigureAwait(false);
        await ForkAsync(right, scope, key, plan, members.Single(peer => string.Equals(peer.PeerId, "b", StringComparison.Ordinal)), settings, 1, cancellationToken).ConfigureAwait(false);
        RepositorySnapshot original = await left.ExportAsync(cancellationToken).ConfigureAwait(false);
        await left.ImportAsync(await right.ExportAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DurableEntry> candidates = await left.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false);
        Assert.Equal(2, candidates.Count);
        Assert.Empty(await right.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false));
        StateConflict conflict = ConflictInspection.Describe(candidates);
        string[] versions = candidates.Select(entry => entry.Version).Order(StringComparer.Ordinal).ToArray();
        NodeValue? value = settings ? (await ConflictAutoMerge.CreateAsync(candidates, left, cancellationToken).ConfigureAwait(false)).Value
                                    : null;
        string hash = settings ? ContractJson.Hash(new { conflict.Id, versions, value })
                               : ContractJson.Hash(new { Kind = "source.retire", conflict.Id, versions, plan.Revision });
        Guid id = await DerivedRootIdentity.CreateAsync(left, candidates, hash, cancellationToken).ConfigureAwait(false);
        ConflictResolveRequest request = new(id, conflict.Id, versions, null, value, true);
        bool changed = state is "changed";
        bool fresh = state is "fresh" or "changed", aborted = state is "aborted", participant = state is "participant", committed = state is "committed";
        if (fresh)
        {
            await service.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            Assert.Null(await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false));
        }
        else if (aborted)
        {
            // 旧版と同じく、B がまだ A の版を持たない時点で保存します。失敗記録のモックではありません。
            if (settings)
            {
                Assert.Equal(EOutcome.Failed, (await service.ResolveAsync(request, cancellationToken).ConfigureAwait(false)).Shared.Outcome);
            }
            else
            {
                await first.ReplicateFixedAsync(id, [new(scope, key, null, null, versions)], members, cancellationToken).ConfigureAwait(false);
            }
            Assert.Equal("Persistence.VersionConflict", (await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false))?.Reason);
            Assert.Equal("Persistence.Aborted", (await right.ReadReceiptAsync(id, cancellationToken).ConfigureAwait(false))?.Reason);
        }
        else if (participant)
        {
            await right.AbortPreparedAsync(id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ReplicationJournal journal = new(left);
            EOutcome outcome = committed ? EOutcome.Succeeded
                                         : EOutcome.Unknown;
            await journal.SaveAsync(new(id, hash, outcome, [], ReplicationJournal.CommitDecided), cancellationToken).ConfigureAwait(false);
        }
        DurableReceipt? previous = await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false);
        await right.ImportAsync(original, cancellationToken).ConfigureAwait(false);
        Assert.Equal(2, (await right.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false)).Count);
        if (changed)
        {
            await CheckStaleViewAsync(first, left, a, registry, candidates, previousMembers, cancellationToken).ConfigureAwait(false);
            Assert.Null(await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false));
            b.GetEffective = _ => null;
            await service.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            Assert.Null(await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false));
            b.GetEffective = _ => plan;
            Guid writing = Guid.NewGuid();
            NodeValue edit = NodeValue.FromObject(ClusterConflictTests.Stored(definition));
            Assert.Equal(EOutcome.Succeeded, (await right.PrepareAsync(writing, [new("workflows", definition.Id, null, edit)], cancellationToken).ConfigureAwait(false)).Outcome);
            await service.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            Assert.Null(await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false));
            Assert.Equal("Persistence.Aborted", (await right.AbortPreparedAsync(writing, cancellationToken).ConfigureAwait(false)).Reason);
        }
        await service.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        await service.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        if (!fresh)
        {
            Assert.Equal(ContractJson.Hash(previous), ContractJson.Hash(await first.GetOperationAsync(id, cancellationToken).ConfigureAwait(false)));
        }
        if (!fresh && !aborted)
        {
            Assert.Equal(2, (await left.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false)).Count);
            Assert.Equal(2, (await right.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false)).Count);
            return;
        }
        if (settings && aborted)
        {
            Assert.Equal(EOutcome.Failed, (await service.ResolveAsync(request, cancellationToken).ConfigureAwait(false)).Shared.Outcome);
            Assert.Equal("Conflict.OperationMismatch", (await service.ResolveAsync(request with { UseMergedValue = false }, cancellationToken).ConfigureAwait(false)).Saved.Reason);
        }
        foreach (IDurableRepository store in new IDurableRepository[] { left, right })
        {
            await store.ImportAsync(original, cancellationToken).ConfigureAwait(false);
            Assert.Empty(await store.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false));
            DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(scope, key, cancellationToken).ConfigureAwait(false));
            Assert.Equal(versions, current.MergedVersions!.Order(StringComparer.Ordinal));
            if (settings)
            {
                StoredWorkflow merged = current.Value!.Json.Deserialize<StoredWorkflow>()!;
                Assert.Equal(new NodePosition(1, 2), merged.Definition.Nodes[0].Position);
                Assert.Equal(new NodePosition(2, 3), merged.Definition.Nodes[1].Position);
            }
            else
            {
                Assert.Null(current.Value);
            }
        }
    }

    /// <summary>単独稼働中に取得した確認先では、再合流後の候補を解消しません。</summary>
    /// <returns>合流前の参加者だけを対象にする書き込みを検出します。</returns>
    private static async Task CheckStaleViewAsync(PeerCluster peer, SqliteRepository store, WorkflowStore workflows, NodeRegistry registry,
        IReadOnlyList<DurableEntry> candidates, SourceAssignmentMembership previous, CancellationToken cancellationToken = default){
        Assert.False(previous.IsCurrent());
        AutomaticConflictAttempts attempts = new(peer, store, new(store, workflows, registry));
        Assert.Null(await attempts.MergeAsync(candidates, previous, cancellationToken).ConfigureAwait(false));
        Assert.Equal(2, (await store.GetConflictsAsync(candidates[0].Scope, cancellationToken).ConfigureAwait(false)).Count);
    }

    /// <summary>各 PC で異なるノードを移動するか、別の稼働実体に入力を割り当てます。</summary>
    /// <returns>同じキーの二つの版を作成します。</returns>
    private static async Task ForkAsync(SqliteRepository store, string scope, string key, CompiledWorkflow plan, PeerInfo owner, bool settings, int index, CancellationToken cancellationToken = default)
    {
        Guid operation = Guid.NewGuid();
        NodeValue value;
        if (settings)
        {
            NodeDefinition[] nodes = plan.Definition.Nodes.ToArray();
            nodes[index] = nodes[index] with { Position = new NodePosition(index + 1, index + 2) };
            value = NodeValue.FromObject(ClusterConflictTests.Stored(plan.Definition with { Nodes = nodes }));
        }
        else
        {
            SourcePcAssignment assignment = new(operation, plan.Definition.Id, key, plan.PcSelectionRevisions![key], [owner],
                new(owner.LastSeen, ["a", "b"], []), [owner]);
            value = NodeValue.FromObject(assignment);
        }
        DurableEntry? parent = await store.ReadAsync(scope, key, cancellationToken).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(operation, [new(scope, key, parent?.Version, value)], cancellationToken).ConfigureAwait(false)).Outcome);
    }

    /// <summary>二台のうち一台で受け付ける無効な入力を定義します。</summary>
    /// <returns>開始を指示しない限り発火しないタイマーです。</returns>
    private static WorkflowDefinition Definition() => new("inactive-rejoin", "Disabled", [
        new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["a","b"]}""")),
        new(Receiver, "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true),
    ], [new("pc", "value", Receiver, PcSelectionPorts.Execution)], Enabled: false);
}
