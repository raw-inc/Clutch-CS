using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterConflicts.ClusterConflictTests;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterConflicts;

/// <summary>親の操作結果がない状態での分断・再参加と、競合を解消した後の回収を確認します。</summary>
public sealed class ConfigurationMergeRetentionTests
{
    /// <summary>分断中に両側で複数回編集しても、独立したノードの変更を両方残します。</summary>
    /// <returns>実通信で共有した定義の内容と、対象および別のワークフローの実行結果です。</returns>
    [Fact]
    public async Task IndependentEditsAfterRetirementCanRunOnRejoinAsync()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]).ConfigureAwait(true);
        WorkflowDefinition original = Definition();
        DurableReceipt saved = await fixture.Peers["a"].ReplicateAsync(Guid.NewGuid(), [new("workflows", original.Id, null, NodeValue.FromObject(Stored(original)))]).ConfigureAwait(true);
        Assert.True(saved.Outcome == EOutcome.Succeeded, saved.ToString());
        await fixture.AssertSharedSaveAsync("a", saved.OperationId).ConfigureAwait(true);
        await Task.WhenAll(fixture.Repositories.Values.Select(RetireAsync)).ConfigureAwait(true);
        await fixture.StopAsync("b").ConfigureAwait(true);
        await fixture.StartAsync("b", networkPort: LargeSynchronizationTests.Port()).ConfigureAwait(true);
        await ManualSafetyFixture.WaitAsync(() => fixture.Peers.Values.All(peer => peer.GetPeers().Count(item => item.Status == EPeerStatus.Ready) == 1)).ConfigureAwait(true);
        foreach (string id in new[] { "a", "b" })
        {
            string version = saved.Entries[0].Version;
            string source = "a";
            int index = string.Equals(id, source, StringComparison.Ordinal) ? 0
                                                                            : 1;
            for (int edit = 1; edit <= 3; edit++)
            {
                WorkflowDefinition changed = Edit(original, index, edit);
                DurableReceipt result = await fixture.Peers[id].ReplicateAsync(Guid.NewGuid(),
                    [new("workflows", original.Id, version, NodeValue.FromObject(Stored(changed)))]).ConfigureAwait(true);
                Assert.Equal(EOutcome.Succeeded, result.Outcome);
                version = Assert.Single(result.Entries).Version;
            }
        }
        await Task.WhenAll(fixture.Repositories.Values.Select(RetireAsync)).ConfigureAwait(true);
        await fixture.StopAsync("b").ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        ConflictRuntime first = new(fixture, "a");
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        ConflictRuntime second = new(fixture, "b");
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await ManualSafetyFixture.WaitAsync(() => fixture.Peers.Values.All(peer => peer.GetPeers().Count(item => item.Status == EPeerStatus.Degraded) == 2)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await first.ExecuteAsync("independent").ConfigureAwait(true)).Outcome);
        await first.Conflicts.ReconcileAsync().ConfigureAwait(true);
        await second.Conflicts.ReconcileAsync().ConfigureAwait(true);
        Assert.Empty(await first.Conflicts.GetAsync().ConfigureAwait(true));
        Assert.Empty(await second.Conflicts.GetAsync().ConfigureAwait(true));
        foreach (IDurableRepository store in fixture.Repositories.Values)
        {
            DurableEntry row = (await store.ReadAsync("workflows", original.Id).ConfigureAwait(true))!;
            WorkflowDefinition merged = row.Value!.Json.Deserialize<StoredWorkflow>()!.Definition;
            Assert.All(merged.Nodes, node => Assert.Equal(new NodePosition(3, 3), node.Position));
            Assert.Empty(Bases(await store.ExportAsync().ConfigureAwait(true)));
        }
        Assert.Equal(EOutcome.Succeeded, (await first.ExecuteAsync(original.Id).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await second.ExecuteAsync(original.Id).ConfigureAwait(true)).Outcome);
    }

    /// <summary>履歴を持たない第三の保存先でも現在候補だけで比較でき、同じ項目の変更は保留されます。</summary>
    /// <returns>保存方式の違い、差分同期時の本文欠落と、解消後の比較元の回収を確認します。</returns>
    [Theory]
    [InlineData("workflows", false)]
    [InlineData("workflow.activation", true)]
    [InlineData("workflows", true)]
    [InlineData("workflow.activation", false)]
    public async Task CurrentCandidatesCarryOnlyTheirVerifiedBaseAsync(string scope, bool json)
    {
        using MediaTestFiles files = new();
        EStorageBackend configuration = json ? EStorageBackend.Json
                                             : EStorageBackend.Sqlite;
        PersistenceOptions options = new(EStorageBackend.Sqlite, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Configuration] = configuration });
        IDurableRepository first = await RepositoryFactory.CreateAsync(Path.Combine(files.Root, "a"), "a", options).ConfigureAwait(true);
        IDurableRepository second = await RepositoryFactory.CreateAsync(Path.Combine(files.Root, "b"), "b", options).ConfigureAwait(true);
        WorkflowDefinition definition = Definition();
        DurableReceipt basis = await first.ApplyBatchAsync(Guid.NewGuid(), [new(scope, definition.Id, null, NodeValue.FromObject(Stored(definition)))]).ConfigureAwait(true);
        await RetireAsync(first).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await first.ReadReceiptAsync(basis.OperationId).ConfigureAwait(true))?.Reason);
        Assert.True(await second.ImportAsync(await first.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        foreach (bool competing in new[] { false, true })
        {
            string root = Path.Combine(files.Root, Guid.NewGuid().ToString("N"));
            IDurableRepository third = await RepositoryFactory.CreateAsync(root, "c", options).ConfigureAwait(true);
            if (!competing)
            {
                await ChangeAsync(first, scope, definition, 0, 2).ConfigureAwait(true);
                await ChangeAsync(second, scope, definition, 1, 3).ConfigureAwait(true);
            }
            else
            {
                await ChangeAsync(second, scope, definition, 0, 4).ConfigureAwait(true);
            }
            Assert.True(await third.ImportAsync(await first.ReadCurrentStateAsync().ConfigureAwait(true)).ConfigureAwait(true));
            Assert.False(await third.ImportAsync(await second.ReadCurrentStateAsync().ConfigureAwait(true)).ConfigureAwait(true));
            third = await RepositoryFactory.CreateAsync(root, "c", options).ConfigureAwait(true);
            IReadOnlyList<DurableEntry> candidates = await third.GetConflictsAsync(scope).ConfigureAwait(true);
            Assert.Equal(2, candidates.Count);
            (bool safe, NodeValue? value) = await ConflictAutoMerge.CreateAsync(candidates, third).ConfigureAwait(true);
            Assert.Equal(!competing, safe);
            if (!competing)
            {
                WorkflowDefinition merged = value!.Json.Deserialize<StoredWorkflow>()!.Definition;
                Assert.Equal(new NodePosition(2, 2), merged.Nodes[0].Position);
                Assert.Equal(new NodePosition(3, 3), merged.Nodes[1].Position);
            }
            RepositorySnapshot current = await third.ReadCurrentStateAsync().ConfigureAwait(true);
            Assert.Single(Bases(current));
            IDurableRepository missing = await RepositoryFactory.CreateAsync(root + "-missing", "d", options).ConfigureAwait(true);
            await missing.ImportAsync(current with { CausalEntries = current.CausalEntries!.Select(item => item with { MergeBases = null }).ToArray() }).ConfigureAwait(true);
            Assert.False((await ConflictAutoMerge.CreateAsync(candidates, missing).ConfigureAwait(true)).Safe);
            RepositoryCausalEntry[] corrupted = current.CausalEntries!.Select(item => item with
            {
                MergeBases = item.MergeBases?.Select(basis => basis with { Hash = "different" }).ToArray(),
            }).ToArray();

            await missing.ImportAsync(current with { CausalEntries = corrupted }).ConfigureAwait(true);
            Assert.False((await ConflictAutoMerge.CreateAsync(candidates.Reverse().ToArray(), missing).ConfigureAwait(true)).Safe);
            DurableReceipt resolved = await third.ResolveConflictAsync(Guid.NewGuid(), scope, definition.Id,
                candidates.Select(item => item.Version).ToArray(), candidates[0].Value).ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, resolved.Outcome);
            Assert.Empty(Bases(await third.ExportAsync().ConfigureAwait(true)));
        }
    }

    /// <summary>同じ二つの親を別々に統合した旧形式の候補には、前後関係のない比較元が二つあります。</summary>
    /// <returns>受信した順序を変えても一方を自動採用しないことを確認します。</returns>
    [Fact]
    public async Task AmbiguousLegacyAncestorsDoNotDependOnEnumerationOrderAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository store = await RepositoryFactory.CreateAsync(files.Root, "a", new()).ConfigureAwait(true);
        string scope = "workflows";
        WorkflowDefinition original = Definition();
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        DurableEntry left = new(scope, original.Id, first.ToString("N"), NodeValue.FromObject(Stored(Edit(original, 0, 1))));
        DurableEntry right = new(scope, original.Id, second.ToString("N"), NodeValue.FromObject(Stored(Edit(original, 0, 2))));
        Assert.True(await store.ImportAsync(new([], [
            new(first, "one", EOutcome.Succeeded, [left]),
            new(second, "two", EOutcome.Succeeded, [right]),
        ])).ConfigureAwait(true));
        DurableEntry a = new(scope, original.Id, Guid.NewGuid().ToString("N"), left.Value, left.Version, [left.Version, right.Version]);
        DurableEntry b = new(scope, original.Id, Guid.NewGuid().ToString("N"), right.Value, right.Version, [right.Version, left.Version]);
        Assert.Null(await ConflictAncestry.FindAsync([a, b], store).ConfigureAwait(true));
        Assert.Null(await ConflictAncestry.FindAsync([b, a], store).ConfigureAwait(true));
    }

    /// <summary>予定日時や各 PC の時計を変更せず、操作の保守日時だけを進めます。</summary>
    /// <returns>共有履歴の圧縮と期限削除の完了です。</returns>
    internal static async Task RetireAsync(IDurableRepository repository)
    {
        using HistoryArchiveService archive = new(repository);
        DataRetentionSettings settings = new(7, null, new Dictionary<ERetentionCategory, RetentionWindow> { [ERetentionCategory.SharedHistory] = new(7, 30) });
        DateTimeOffset start = DateTimeOffset.UtcNow;
        foreach (int day in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), settings, start.AddDays(day)).ConfigureAwait(true);
            }
        }
    }

    /// <summary>同じキーの親版だけを置き換えます。</summary>
    /// <returns>保存が成功したことの確認です。</returns>
    private static async Task ChangeAsync(IDurableRepository store, string scope, WorkflowDefinition original, int index, int position)
    {
        string? version = (await store.ReadAsync(scope, original.Id).ConfigureAwait(true))?.Version;
        DurableReceipt changed = await store.ApplyBatchAsync(Guid.NewGuid(), [new(scope, original.Id, version, NodeValue.FromObject(Stored(Edit(original, index, position))))]).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, changed.Outcome);
    }

    /// <summary>操作本文を含めず、現在の設定と一緒に届く比較元だけを列挙します。</summary>
    /// <returns>一つの分岐の起点です。</returns>
    private static IEnumerable<ConfigurationMergeBase> Bases(RepositorySnapshot snapshot) => snapshot.CausalEntries!.SelectMany(item => item.MergeBases ?? []);

    /// <summary>互いに独立して編集できる二つのノードを用意します。</summary>
    /// <returns>分離前の定義です。</returns>
    private static WorkflowDefinition Definition()
    {
        NodeDefinition one = new("one", "test.action", JsonSerializer.SerializeToElement(new { }));
        return new("changed", "base", [one, one with { Id = "two" }], []);
    }

    /// <summary>指定ノードの座標だけを変更します。</summary>
    /// <returns>変更済みの定義です。</returns>
    private static WorkflowDefinition Edit(WorkflowDefinition original, int index, int position)
    {
        NodeDefinition[] nodes = original.Nodes.ToArray();
        nodes[index] = nodes[index] with { Position = new NodePosition(position, position) };
        return original with { Nodes = nodes };
    }
}
