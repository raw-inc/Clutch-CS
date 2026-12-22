using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Detached;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Editing;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Detached;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;

/// <summary>離脱中の設定保存と再参加後の比較・共有を実UDPで検証します。</summary>
public sealed class DetachedWorkflowTests
{
    /// <summary>未実施が確定した統合だけ、新しい明示操作で取消または再比較できます。</summary>
    /// <returns>旧操作結果固定と、保護解除後の明示操作です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedUnstartedIntegrationAllowsNewExplicitDecision(bool discard)
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await StartAsync(fixture);
        WorkflowStore store = Store(fixture, "a", new(StringComparer.Ordinal));
        WorkflowDefinition original = new("demo", "original", [], []);
        WorkflowSaveResult initial = await store.SaveAsync(new(Guid.NewGuid(), original, null));
        await AssertSharedAsync(fixture, initial, "demo");
        await fixture.Peers["a"].DetachAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"], EPeerStatus.Detached);
        WorkflowSaveResult local = await store.SaveAsync(new(Guid.NewGuid(), original with { Name = "local" }, initial.Revision));
        Assert.True(local.LocalOnly);
        Assert.Equal(EOutcome.Succeeded, local.Saved.Outcome);
        await fixture.Peers["a"].RejoinAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]);
        store.IsRestoreLocked = id => true;
        DetachedWorkflowResolution request = new(Guid.NewGuid(), original.Id, local.Revision!, new Dictionary<string, EEditResolution>(StringComparer.Ordinal), ExpectedCurrentRevision: initial.Revision, CurrentRevisionConfirmed: true);
        WorkflowMergeResult rejected = await store.ResolveDetachedAsync(request);
        Assert.Equal(EOutcome.NotExecuted, Assert.IsType<WorkflowSaveResult>(rejected.Save).Saved.Outcome);
        Assert.True(Assert.Single(await store.GetDetachedAsync()).IntegrationRetryAllowed);
        store.IsRestoreLocked = null;
        WorkflowMergeResult next = await store.ResolveDetachedAsync(request with { OperationId = Guid.NewGuid(), Discard = discard });
        WorkflowSaveResult decision = Assert.IsType<WorkflowSaveResult>(next.Save);
        Assert.True(decision.Saved.Outcome == EOutcome.Succeeded, decision.Saved.ToString());
        if (!discard)
        {
            await AssertSharedAsync(fixture, decision, original.Id).ConfigureAwait(true);
        }
        Assert.Empty(await store.GetDetachedAsync());
        Assert.Equal(ContractJson.Hash(rejected), ContractJson.Hash(await store.ResolveDetachedAsync(request)));
    }

    /// <summary>ローカル保存は即時利用しても共有正本を変えず、再参加で非競合だけを共有します。</summary>
    /// <returns>ローカル版と共有版の分離です。</returns>
    [Fact]
    public async Task LocalSaveRemainsIndependentThenMergesAfterExplicitRejoin()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await StartAsync(fixture);
        Dictionary<string, CompiledWorkflow> active = new(StringComparer.Ordinal);
        WorkflowStore first = Store(fixture, "a", active);
        WorkflowStore second = Store(fixture, "b", new(StringComparer.Ordinal));
        WorkflowDefinition definition = new("demo", "original", [], []);
        WorkflowSaveResult initial = await first.SaveAsync(new(Guid.NewGuid(), definition, null));
        await AssertSharedAsync(fixture, initial, "demo");
        await fixture.Peers["a"].DetachAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"], EPeerStatus.Detached);
        WorkflowSaveRequest request = new(Guid.NewGuid(), definition with { Name = "local" }, initial.Revision);
        WorkflowSaveResult local = await first.SaveAsync(request);
        Assert.Equal(EOutcome.Succeeded, local.Saved.Outcome);
        Assert.Equal(EOutcome.NotExecuted, local.Shared.Outcome);
        Assert.True(local.LocalOnly);
        Assert.True((await first.GetAsync("demo"))!.LocalOnly);
        Assert.Equal("local", active["demo"].Definition.Name);
        Assert.Equal("original", (await second.GetAsync("demo"))!.Definition.Name);
        Assert.Equal("local", Assert.Single(await first.ListAsync()).Definition.Name);
        first.CanEditDetached = () => false;
        Assert.Equal(EOutcome.NotExecuted, (await first.SaveAsync(request with { OperationId = Guid.NewGuid(), ExpectedRevision = local.Revision })).Saved.Outcome);
        first.CanEditDetached = () => true;
        await fixture.Peers["a"].RejoinAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]);
        Assert.Single(await first.GetDetachedAsync());

        // 共有の確定応答が遅れた場合は、同じ統合操作を照会して完了を確認します。
        using CancellationTokenSource confirmation = new(TimeSpan.FromSeconds(15));
        Guid? integrationOperation = null;
        do
        {
            await first.ReconcileDetachedAsync(confirmation.Token);
            IReadOnlyList<DetachedWorkflowState> pending = await first.GetDetachedAsync(confirmation.Token);
            if (pending.Count == 0)
            {
                break;
            }
            if (Assert.Single(pending).IntegrationOperationId is Guid operation)
            {
                integrationOperation ??= operation;
                Assert.Equal(integrationOperation, operation);
            }
            await Task.Delay(25, confirmation.Token);
        }
        while (true);
        Assert.Empty(await first.GetDetachedAsync());
        Assert.Equal("local", (await second.GetAsync("demo"))!.Definition.Name);
        Assert.False((await first.GetAsync("demo"))!.LocalOnly);
        Assert.True((await first.GetSaveOperationAsync(request.OperationId))!.LocalOnly);
    }

    /// <summary>未観測の共有変更を上書きせず、確認済み比較または明示取消だけで閉じます。</summary>
    /// <returns>競合保持・比較版検証・元取消結果です。</returns>
    [Fact]
    public async Task RejoinRetainsConflictAndDiscardHasStableOriginalResult()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await StartAsync(fixture);
        WorkflowStore first = Store(fixture, "a", new(StringComparer.Ordinal));
        WorkflowStore second = Store(fixture, "b", new(StringComparer.Ordinal));
        WorkflowDefinition definition = new("demo", "original", [], []);
        WorkflowSaveResult initial = await first.SaveAsync(new(Guid.NewGuid(), definition, null));
        await AssertSharedAsync(fixture, initial, "demo");
        await fixture.Peers["a"].DetachAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"], EPeerStatus.Detached);
        WorkflowSaveResult local = await first.SaveAsync(new(Guid.NewGuid(), definition with { Name = "local" }, initial.Revision));
        WorkflowSaveResult remote = await second.SaveAsync(new(Guid.NewGuid(), definition with { Name = "remote" }, initial.Revision));
        Assert.Equal(EOutcome.Succeeded, remote.Shared.Outcome);
        await fixture.Peers["a"].RejoinAsync();
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]);
        await first.ReconcileDetachedAsync();
        DetachedWorkflowState pending = Assert.Single(await first.GetDetachedAsync());
        Assert.NotEmpty(pending.Conflicts);
        DetachedWorkflowResolution stale = new(Guid.NewGuid(), "demo", local.Revision!, new Dictionary<string, EEditResolution>(StringComparer.Ordinal) { ["/name"] = EEditResolution.UseEdited }, ExpectedCurrentRevision: initial.Revision, CurrentRevisionConfirmed: true);
        Assert.NotEmpty((await first.ResolveDetachedAsync(stale)).Validation);
        Assert.Equal("remote", (await second.GetAsync("demo"))!.Definition.Name);
        DetachedWorkflowResolution discard = stale with { OperationId = Guid.NewGuid(), Discard = true };
        WorkflowMergeResult discarded = await first.ResolveDetachedAsync(discard);
        Assert.Equal(EOutcome.Succeeded, discarded.Save!.Saved.Outcome);
        Assert.True(discarded.Save.LocalOnly);
        Assert.Equal("Detached.Discarded", discarded.Save.Shared.Reason);
        Assert.Empty(await first.GetDetachedAsync());
        Assert.Equal(ContractJson.Hash(discarded), ContractJson.Hash(await first.ResolveDetachedAsync(discard)));
        Assert.Equal(ContractJson.Hash(discarded.Save), ContractJson.Hash(await first.GetSaveOperationAsync(discard.OperationId)));
    }

    /// <summary>編集保護で開始されなかった統合は、履歴整理の後でも明示的に再比較または破棄できます。</summary>
    /// <returns>元の結果と共有版の保護、保留を解消した後の履歴回収を確認します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PendingIntegrationKeepsOriginalDecisionAsync(bool discard, bool json)
    {
        using MediaTestFiles files = new();
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        if (json)
        {
            fixture.Repositories["a"] = new JsonFileRepository(Path.Combine(files.Root, "state.json"));
        }
        await StartAsync(fixture).ConfigureAwait(true);
        WorkflowStore store = Store(fixture, "a", new(StringComparer.Ordinal));
        WorkflowDefinition original = new("demo", "original", [], []);
        WorkflowSaveResult initial = await store.SaveAsync(new(Guid.NewGuid(), original, null)).ConfigureAwait(true);
        await AssertSharedAsync(fixture, initial, "demo").ConfigureAwait(true);
        await fixture.Peers["a"].DetachAsync().ConfigureAwait(true);
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"], EPeerStatus.Detached).ConfigureAwait(true);
        WorkflowSaveResult local = await store.SaveAsync(new(Guid.NewGuid(), original with { Name = "local" }, initial.Revision)).ConfigureAwait(true);
        Assert.True(local.LocalOnly);
        Assert.Equal(EOutcome.Succeeded, local.Saved.Outcome);
        await fixture.Peers["a"].RejoinAsync().ConfigureAwait(true);
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]).ConfigureAwait(true);
        store.IsRestoreLocked = _ => true;
        DetachedWorkflowResolution request = new(Guid.NewGuid(), original.Id, local.Revision!, new Dictionary<string, EEditResolution>(StringComparer.Ordinal),
            ExpectedCurrentRevision: initial.Revision, CurrentRevisionConfirmed: true);
        WorkflowMergeResult rejected = await store.ResolveDetachedAsync(request).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, Assert.IsType<WorkflowSaveResult>(rejected.Save).Saved.Outcome);
        store.IsRestoreLocked = null;
        await RetireAsync(fixture.Repositories["a"]).ConfigureAwait(true);
        Assert.True(Assert.Single(await store.GetDetachedAsync().ConfigureAwait(true)).IntegrationRetryAllowed);
        Assert.Null(await store.GetSaveOperationAsync(initial.OperationId).ConfigureAwait(true));
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]).ConfigureAwait(true);
        WorkflowSaveResult other = await store.SaveAsync(new(Guid.NewGuid(), new("other", "another", [], []), null)).ConfigureAwait(true);
        await AssertSharedAsync(fixture, other, "other").ConfigureAwait(true);
        DetachedWorkflowResolution changed = request with { OperationId = Guid.NewGuid(), ExpectedCurrentRevision = "stale" };
        Assert.NotEmpty((await store.ResolveDetachedAsync(changed).ConfigureAwait(true)).Validation);
        WorkflowMergeResult resolved = await store.ResolveDetachedAsync(request with { OperationId = Guid.NewGuid(), Discard = discard }).ConfigureAwait(true);
        WorkflowSaveResult decision = Assert.IsType<WorkflowSaveResult>(resolved.Save);
        Assert.True(decision.Saved.Outcome == EOutcome.Succeeded, decision.Saved.ToString());
        if (!discard)
        {
            await AssertSharedAsync(fixture, decision, original.Id).ConfigureAwait(true);
        }
        Assert.Empty(await store.GetDetachedAsync().ConfigureAwait(true));
        Assert.Equal(ContractJson.Hash(rejected), ContractJson.Hash(await store.ResolveDetachedAsync(request).ConfigureAwait(true)));
        Assert.Equal(discard ? "original"
                             : "local", (await store.GetAsync(original.Id).ConfigureAwait(true))!.Definition.Name);
        await RetireAsync(fixture.Repositories["a"], 35).ConfigureAwait(true);
        Assert.Null(await store.GetSaveOperationAsync(request.OperationId).ConfigureAwait(true));
    }

    /// <summary>共有成功後、保留の解除だけが中断しても、既存の定義を保存し直しません。</summary>
    /// <returns>同じ ID だけでは別の変更を取り込んだことにしないことも確認します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileRequiresTheExactSavedRequestAfterRetirementAsync(bool mismatch)
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await StartAsync(fixture).ConfigureAwait(true);
        WorkflowStore store = Store(fixture, "a", new(StringComparer.Ordinal));
        IDurableRepository repository = fixture.Repositories["a"];
        WorkflowDefinition definition = new("demo", "integrated", [], []);
        WorkflowSaveRequest save = new(Guid.NewGuid(), definition, null);
        await AssertSharedAsync(fixture, await store.SaveAsync(save).ConfigureAwait(true), definition.Id).ConfigureAwait(true);
        StoredWorkflow local = (await store.GetAsync(definition.Id).ConfigureAwait(true))!;
        if (mismatch)
        {
            save = save with { Definition = definition with { Name = "different" } };
        }
        DetachedWorkflowRecord pending = new(null, local, Integration: save);
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(),
            [new("peer:a:detached-workflows", definition.Id, null, NodeValue.FromObject(pending))]).ConfigureAwait(true)).Outcome);
        await RetireAsync(repository).ConfigureAwait(true);
        DurableEntry? before = await repository.ReadAsync("workflows", definition.Id).ConfigureAwait(true);
        await store.ReconcileDetachedAsync().ConfigureAwait(true);
        Assert.Equal(before!.Version, (await repository.ReadAsync("workflows", definition.Id).ConfigureAwait(true))!.Version);
        if (mismatch)
        {
            Assert.False(Assert.Single(await store.GetDetachedAsync().ConfigureAwait(true)).IntegrationRetryAllowed);
        }
        else
        {
            Assert.Empty(await store.GetDetachedAsync().ConfigureAwait(true));
        }
    }

    /// <summary>片側だけの保存でも成功が返るため、元の保存に参加した実体と両方の共有版を照合します。</summary>
    /// <returns>同じ操作が二つの保存先に反映されたことの確認です。</returns>
    private static async Task AssertSharedAsync(ManualSafetyFixture fixture, WorkflowSaveResult result, string workflowId)
    {
        Assert.True(result.Shared.Outcome == EOutcome.Succeeded, result.Shared.ToString());
        DurableEntry? members = await fixture.Repositories["a"].ReadAsync("cluster:replication-members", result.OperationId.ToString("N")).ConfigureAwait(false);
        PeerInfo[] confirmed = Assert.IsType<DurableEntry>(members).Value!.Json.Deserialize<PeerInfo[]>()!;
        Assert.Equal(fixture.Peers.Values.Select(peer => peer.LocalInstanceId).Order(), confirmed.Select(peer => peer.InstanceId).Order());
        foreach (IDurableRepository repository in fixture.Repositories.Values)
        {
            DurableEntry? entry = await repository.ReadAsync("workflows", workflowId).ConfigureAwait(false);
            StoredWorkflow saved = Assert.IsType<DurableEntry>(entry).Value!.Json.Deserialize<StoredWorkflow>()!;
            Assert.Equal(result.Revision, saved.Revision);
            Assert.Equal(EOutcome.Succeeded, (await repository.ReadReceiptAsync(result.OperationId).ConfigureAwait(false))?.Outcome);
        }
    }

    /// <summary>OS の時計は変えず、保存直後、圧縮後、保持期限後の順に保守を行います。</summary>
    /// <returns>通常の保持期間を超えた保存先です。</returns>
    private static async Task RetireAsync(IDurableRepository repository, int offset = 0)
    {
        using HistoryArchiveService archive = new(repository);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset now = DateTimeOffset.UtcNow.AddDays(offset);
        foreach (int days in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(days)).ConfigureAwait(true);
            }
        }
    }

    /// <summary>同じ共有状態を使う二Peerを開始します。</summary>
    /// <returns>実参加確認です。</returns>
    private static async Task StartAsync(ManualSafetyFixture fixture)
    {
        await fixture.StartAsync("a", true).ConfigureAwait(false);
        await fixture.StartAsync("b").ConfigureAwait(false);
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]).ConfigureAwait(false);
    }

    /// <summary>有効版の実採用を観測できる通常storeを作ります。</summary>
    /// <returns>保存・比較・適用を行うstoreです。</returns>
    private static WorkflowStore Store(ManualSafetyFixture fixture, string id, Dictionary<string, CompiledWorkflow> effective) => new(fixture.Repositories[id], fixture.Peers[id], new WorkflowCompiler(new NodeRegistry([])))
    {
        GetEffective = workflow => effective.GetValueOrDefault(workflow),
        ActivateHandler = (workflow, token) =>
        {
            effective[workflow.Definition.Id] = workflow;
            return Task.FromResult(new ConfigurationPhaseResult(EOutcome.Succeeded));
        },
    };
}
