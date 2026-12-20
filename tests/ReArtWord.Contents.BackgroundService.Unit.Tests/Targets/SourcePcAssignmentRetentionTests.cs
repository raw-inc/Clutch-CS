using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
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
using ReArtWord.Contents.BackgroundService.Unit.Tests.Observability;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>履歴の期限と、継続待受の担当を確認できる期間を区別します。</summary>
public sealed class SourcePcAssignmentRetentionTests
{
    private const string Workflow = "retention";
    private const string Node = "listener";
    private static string Scope => SourcePcAssignments.ScopePrefix + Workflow;

    /// <summary>明示離脱中の担当はローカルの保存結果だけで確認し、共有担当は変更しません。</summary>
    /// <returns>期限経過後も同じローカル操作と共有操作を区別できることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedListenerKeepsItsOwnConfirmationAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SourcePcAssignment shared = await AssignAsync(store, peer, null).ConfigureAwait(true);
        await peer.DetachAsync().ConfigureAwait(true);
        SourcePcAssignment local = await AssignAsync(store, peer, null).ConfigureAwait(true);
        Assert.NotEqual(shared.OperationId, local.OperationId);
        await MaintainAsync(store, 0, 9, 32).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(local.OperationId).ConfigureAwait(true))?.Outcome);
        Assert.Equal(local.OperationId, (await AssignAsync(store, peer, null).ConfigureAwait(true)).OperationId);
        Assert.Equal(shared.OperationId.ToString("N"), (await store.ReadAsync(Scope, Node).ConfigureAwait(true))?.Version);
        await AssertConfirmedAsync(store, shared).ConfigureAwait(true);
    }

    /// <summary>現在の担当だけを残し、交代した担当と通常の複製結果は回収します。</summary>
    /// <returns>圧縮・期限削除・再読込後の担当と操作の照合です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyCurrentAssignmentKeepsItsConfirmationAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        Guid ordinary = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await peer.ReplicateAsync(ordinary, [new("workflow:other", Node, null, NodeValue.FromObject(1))]).ConfigureAwait(true)).Outcome);
        SourcePcAssignment first = await AssignAsync(store, peer, null).ConfigureAwait(true);
        await MaintainAsync(store, 0, 9, 32).ConfigureAwait(true);
        IDurableRepository reopened = Repository(files.Root, json);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await reopened.ReadReceiptAsync(ordinary).ConfigureAwait(true))?.Reason);
        Assert.Null(await reopened.ReadAsync("cluster:operations", ordinary.ToString("N")).ConfigureAwait(true));
        await AssertConfirmedAsync(reopened, first).ConfigureAwait(true);
        Guid id = Guid.NewGuid();
        SourcePcAssignment next = first with { OperationId = id };
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(Scope, Node).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await peer.ReplicateFixedAsync(id, [new(Scope, Node, current.Version, NodeValue.FromObject(next))], peer.GetPeers().ToArray()).ConfigureAwait(true)).Outcome);
        await MaintainAsync(store, 0, 9, 32).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(first.OperationId).ConfigureAwait(true))?.Reason);
        Assert.Null(await store.ReadAsync("cluster:operations", first.OperationId.ToString("N")).ConfigureAwait(true));
        await AssertConfirmedAsync(store, next).ConfigureAwait(true);
    }

    /// <summary>圧縮後に担当が再び参照している結果も、期限削除の直前に照合します。</summary>
    /// <returns>未圧縮の一覧から外れた元の結果だけが保護され、復元操作自体は期限切れになることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedArchivedConfirmationSurvivesDeletionAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SourcePcAssignment first = await AssignAsync(store, peer, null).ConfigureAwait(true);
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(Scope, Node).ConfigureAwait(true));
        DurableReceipt removed = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Node, current.Version, null)]).ConfigureAwait(true);
        await MaintainAsync(store, 0, 9).ConfigureAwait(true);
        Assert.DoesNotContain((await store.ExportAsync().ConfigureAwait(true)).Receipts, item => item.OperationId == first.OperationId);
        await AssertConfirmedAsync(store, first).ConfigureAwait(true);
        DurableReceipt restored = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Node, Assert.Single(removed.Entries).Version, current.Value)]).ConfigureAwait(true);
        await MaintainAsync(store, 9, 42).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(restored.OperationId).ConfigureAwait(true))?.Reason);
        await AssertConfirmedAsync(store, first).ConfigureAwait(true);
        Assert.Equal(first.OperationId, (await AssignAsync(store, peer, removed.OperationId.ToString("N")).ConfigureAwait(true)).OperationId);
    }

    /// <summary>旧DBと同じく、参照先の操作だけが既に期限切れの担当を再確定します。</summary>
    /// <returns>元の操作を復活させず、新しい操作で一度だけ同じ選択を確定することの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredAssignmentIsReplacedOnceWithoutReplayingTheOldOperationAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SourcePcAssignment first = await AssignAsync(store, peer, null).ConfigureAwait(true);

        // 参照を外して実際に期限削除した後、操作履歴を戻さず担当の値だけを復元します。
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(Scope, Node).ConfigureAwait(true));
        DurableReceipt removed = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Node, current.Version, null)]).ConfigureAwait(true);
        await MaintainAsync(store, 0, 9, 32).ConfigureAwait(true);
        DurableReceipt restored = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Node, Assert.Single(removed.Entries).Version, current.Value)]).ConfigureAwait(true);
        string version = Assert.Single(restored.Entries).Version;
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await peer.GetOperationAsync(first.OperationId).ConfigureAwait(true))?.Reason);

        // 他の更新がこの版を予約している間は、再確定の複製自体を始めません。
        Guid pending = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await store.PrepareAsync(pending, [new(Scope, Node, version, null)]).ConfigureAwait(true)).Outcome);
        await AssertDeferredAsync(store, peer, version, "source.assignmentExpired").ConfigureAwait(true);
        Assert.True(await store.HasPendingWriteAsync(Scope, Node).ConfigureAwait(true));
        _ = await store.AbortPreparedAsync(pending).ConfigureAwait(true);
        SourcePcAssignment replacement = await AssignAsync(store, peer, version).ConfigureAwait(true);
        Assert.NotEqual(first.OperationId, replacement.OperationId);
        Assert.Equal(first.ChoiceRevision, replacement.ChoiceRevision);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(first.OperationId).ConfigureAwait(true))?.Reason);
        await AssertConfirmedAsync(store, replacement).ConfigureAwait(true);
    }

    /// <summary>確定操作の欠落や、解決していない共有判断を期限切れとみなしません。</summary>
    /// <returns>旧担当を公開せず、置換しないことの確認です。</returns>
    [Theory]
    [InlineData(null)]
    [InlineData(EOutcome.Unknown)]
    [InlineData(EOutcome.Failed)]
    [InlineData(EOutcome.Succeeded)]
    public async Task UnconfirmedAssignmentIsNotReissuedAsync(EOutcome? outcome)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SourcePcAssignment first = await AssignAsync(store, peer, null).ConfigureAwait(true);
        Guid missing = Guid.NewGuid();
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(Scope, Node).ConfigureAwait(true));
        DurableReceipt saved = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Node, current.Version, NodeValue.FromObject(first with { OperationId = missing }))]).ConfigureAwait(true);
        if (outcome.HasValue)
        {
            DurableReceipt result = new(missing, "pending", outcome.Value, [], "Replication.InProgress");
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new("cluster:operations", missing.ToString("N"), null, NodeValue.FromObject(result))]).ConfigureAwait(true)).Outcome);
        }
        await AssertDeferredAsync(store, peer, Assert.Single(saved.Entries).Version, "source.assignmentUnconfirmed").ConfigureAwait(true);
    }

    /// <summary>対象 WF が異なる候補を採用せず、解消できない競合を通知します。</summary>
    /// <returns>担当記録が競合したまま再確認しても、警告は一度だけ記録されます。</returns>
    [Fact]
    public async Task UnresolvedAssignmentConflictHasItsOwnDiagnosticAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SourcePcAssignment first = await AssignAsync(store, peer, null).ConfigureAwait(true);
        SqliteRepository branch = new(Path.Combine(files.Root, "branch.db"));
        SourcePcAssignment other = first with { WorkflowId = "other", OperationId = Guid.NewGuid() };
        Assert.Equal(EOutcome.Succeeded, (await branch.ApplyBatchAsync(other.OperationId, [new(Scope, Node, null, NodeValue.FromObject(other))]).ConfigureAwait(true)).Outcome);
        Assert.False(await store.ImportAsync(await branch.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        Assert.NotEmpty(await store.GetConflictsAsync(Scope).ConfigureAwait(true));
        await AssertDeferredAsync(store, peer, (await store.ReadAsync(Scope, Node).ConfigureAwait(true))?.Version, "source.assignmentConflict").ConfigureAwait(true);
    }

    /// <summary>未確認のまま担当の版を進めたり、置換操作の記録を増やしたりしないことを確認します。</summary>
    /// <returns>保留状態の検証です。</returns>
    private static async Task AssertDeferredAsync(IDurableRepository store, PeerCluster peer, string? version, string reason)
    {
        int operations = (await store.ListAsync("cluster:operations").ConfigureAwait(true)).Count;
        NodeRegistry registry = Registry();
        RecordingWorkflowLog log = new();
        SourceSupervisor sources = new(registry, peer, new WorkflowEngine(registry, peer, peer), new(peer), log: log);
        await using ConfiguredAsyncDisposable sourceLifetime = sources.ConfigureAwait(true);
        SourcePcAssignments assignments = await BindAsync(sources, registry, peer, store).ConfigureAwait(true);
        await assignments.RefreshAsync().ConfigureAwait(true);
        Assert.Null(assignments.Read(Workflow, Node));
        await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks).ConfigureAwait(true);
        Assert.Empty(sources.AutomaticSourceProblems);
        Assert.Empty(log.Entries);

        assignments = await BindAsync(sources, registry, peer, store, automatic: true).ConfigureAwait(true);
        for (int pass = 0; pass < 3; pass++)
        {
            await assignments.RefreshAsync().ConfigureAwait(true);
            await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks).ConfigureAwait(true);
            Assert.Equal(new AutomaticSourceProblem(Workflow, Node, reason), Assert.Single(sources.AutomaticSourceProblems));
        }
        Assert.Equal("WARN", Assert.Single(log.Entries).Level);
        Assert.Equal(version, (await store.ReadAsync(Scope, Node).ConfigureAwait(true))?.Version);
        Assert.Equal(operations, (await store.ListAsync("cluster:operations").ConfigureAwait(true)).Count);
    }

    /// <summary>同じ保存先を再度開けるように、媒体別のパスを固定します。</summary>
    /// <returns>試験専用の保存先です。</returns>
    private static IDurableRepository Repository(string root, bool json)
    {
        if (json)
        {
            return new JsonFileRepository(Path.Combine(root, "state.json"));
        }
        return new SqliteRepository(Path.Combine(root, "state.db"));
    }

    /// <summary>ループバック上に単独のCoordinatorを作成します。</summary>
    /// <returns>試験用Peerです。</returns>
    private static PeerCluster CreatePeer(IDurableRepository store, string root) => new(
        new ClusterOptions(Guid.NewGuid().ToString("N"), "local", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>担当決定に使うノードだけを登録します。</summary>
    /// <returns>待受とPC選択の登録です。</returns>
    private static NodeRegistry Registry() => new([new PcSelectionNode(), new ScheduleNode()]);

    /// <summary>同一の選択条件で待受の実行計画を反映します。</summary>
    /// <returns>担当の再照合に使うサービスです。</returns>
    private static async Task<SourcePcAssignments> BindAsync(SourceSupervisor sources, NodeRegistry registry, PeerCluster peer, IDurableRepository store, bool automatic = false)
    {
        WorkflowDefinition definition = new(Workflow, "Retention", [
            new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["host"]}""")),
            new(Node, "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: automatic),
        ], [new("pc", "value", Node, PcSelectionPorts.Execution)], Enabled: true);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
        await sources.ApplyAsync(plan).ConfigureAwait(true);
        return new(peer, store, sources, registry, static () => new Dictionary<string, ResourceSample>(StringComparer.Ordinal));
    }

    /// <summary>二度の照合で同じ担当が維持され、想定した親版だけが更新されることを確認します。</summary>
    /// <returns>実際に保存した担当です。</returns>
    internal static async Task<SourcePcAssignment> AssignAsync(IDurableRepository store, PeerCluster peer, string? parent)
    {
        NodeRegistry registry = Registry();
        SourceSupervisor sources = new(registry, peer, new WorkflowEngine(registry, peer, peer), new(peer));
        await using ConfiguredAsyncDisposable lifetime = sources.ConfigureAwait(true);
        SourcePcAssignments assignments = await BindAsync(sources, registry, peer, store).ConfigureAwait(true);
        await assignments.RefreshAsync().ConfigureAwait(true);
        Assert.Equal(peer.LocalInstanceId, Assert.Single(Assert.IsType<TargetResolution>(assignments.Read(Workflow, Node)).Peers).InstanceId);
        string scope = peer.IsDetached ? "peer:" + peer.LocalPeerId + ":" + Scope
                                       : Scope;
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(scope, Node).ConfigureAwait(true));
        Assert.Equal(parent, current.ParentVersion);
        await assignments.RefreshAsync().ConfigureAwait(true);
        Assert.Equal(current.Version, (await store.ReadAsync(scope, Node).ConfigureAwait(true))?.Version);
        return current.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
    }

    /// <summary>圧縮前、圧縮後、総保持期間経過後の順に保守します。</summary>
    /// <returns>基準日時だけを進めた保守の完了です。</returns>
    private static async Task MaintainAsync(IDurableRepository store, params int[] offsets)
    {
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings settings = new(7, 30);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        foreach (int days in offsets)
        {
            for (int i = 0; i < 10; i++)
            {
                await archive.MaintainAsync(new(), settings, start.AddDays(days)).ConfigureAwait(true);
            }
        }
    }

    /// <summary>送信元の複製判断と受信側でも使う結果本文を照合します。</summary>
    /// <returns>現在担当の確認記録の検査です。</returns>
    private static async Task AssertConfirmedAsync(IDurableRepository store, SourcePcAssignment assignment)
    {
        Guid id = assignment.OperationId;
        DurableReceipt receipt = Assert.IsType<DurableReceipt>(await store.ReadReceiptAsync(id).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, receipt.Outcome);
        Assert.Equal(id, Assert.Single(receipt.Entries).Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!.OperationId);
        DurableEntry operation = Assert.IsType<DurableEntry>(await store.ReadAsync("cluster:operations", id.ToString("N")).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, operation.Value!.Json.Deserialize<DurableReceipt>()?.Outcome);
    }
}
