using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Snapshots;

/// <summary>復元元の履歴を整理した後も、最初に選んだ本文だけを使って確認します。</summary>
[Collection("Performance")]
public sealed class SnapshotCandidateRetentionTests
{
    /// <summary>適用直後に応答を失い、復元前の退避が新しい候補になった状態で再照会します。</summary>
    /// <returns>明示指定と日時指定、旧形式の準備要求のいずれでも実処理は一度だけです。</returns>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task OriginalSelectionSurvivesCatalogExpiryAsync(bool json, bool at, bool legacy)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = json ? new JsonFileRepository(Path.Combine(files.Root, "state.json"))
                                        : new SqliteRepository(Path.Combine(files.Root, "state.db"));
        PeerCluster cluster = new(new(Guid.NewGuid().ToString("N"), "one", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, files.Root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync().ConfigureAwait(true);
        SnapshotService service = new(store, cluster, new WorkflowStore(store, cluster, new WorkflowCompiler(new NodeRegistry([]))));
        RuntimeParticipant state = new("value", 1), missing = new("missing", 7);
        service.RegisterRuntime(state);
        service.RegisterRuntime(missing);
        SnapshotTarget target = new(state.Id, "one", ESnapshotKind.Runtime);
        SnapshotRecord original = (await service.CaptureAsync(Guid.NewGuid(), target).ConfigureAwait(true)).Snapshot!;
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(target, original.Id)]);
        if (at)
        {
            // 日時の範囲内に新しく退避が加わります。最初に候補がなかった対象にも適用してはいけません。
            request = new(request.OperationId, [new(target), new(new(missing.Id, "one", ESnapshotKind.Runtime))], original.CapturedAt.AddDays(1));
        }
        state.Current = 10;
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        state.RestoreWait = done.Task;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task<SnapshotRestoreResult> run = service.RestoreAsync(request, caller.Token);
        try
        {
            while (state.Restores == 0)
            {
                await Task.Delay(10, deadline.Token).ConfigureAwait(true);
            }
            await caller.CancelAsync().ConfigureAwait(true);
            Assert.Equal(EOutcome.Unknown, (await run.ConfigureAwait(true)).Outcome);
        }
        finally
        {
            done.TrySetResult();
            await run.ConfigureAwait(true);
        }

        string key = request.OperationId.ToString("N"), scope = "cluster:configuration-operations:restore";
        if (legacy)
        {
            DurableEntry entry = (await store.ReadAsync(scope, key).ConfigureAwait(true))!;
            ConfigurationOperation row = entry.Value!.Json.Deserialize<ConfigurationOperation>()!;
            JsonElement members = JsonSerializer.SerializeToElement(cluster.GetPeers().ToArray());
            NodeValue earlier = NodeValue.FromObject(row with { Context = ConfigurationIdentityContext.Write(members, EDerivedIdFormat.Uuid8) });
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new(scope, key, entry.Version, earlier)]).ConfigureAwait(true)).Outcome);
        }
        await RetireAsync(store).ConfigureAwait(true);
        Assert.Null(await store.ReadAsync("snapshots", original.Id).ConfigureAwait(true));
        SnapshotRestoreResult changed = await service.RecoverAsync(request with { At = DateTimeOffset.UnixEpoch }).ConfigureAwait(true);
        Assert.Equal("Snapshot.OperationMismatch", changed.Reason);
        SnapshotRestoreResult result = await service.RecoverAsync(request, deadline.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, state.Restores);
        Assert.Equal(1, state.Current);
        Assert.Equal(0, missing.Restores);
        if (at)
        {
            Assert.Equal("Snapshot.NoCandidateAtTime", result.Targets.Single(item => string.Equals(item.Target.Id, missing.Id, StringComparison.Ordinal)).Warning);
        }
        ConfigurationOperation? final = await new ConfigurationOperationJournal(store).ReadAsync("restore", request.OperationId).ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Array, final!.Context!.Value.ValueKind);
        SnapshotCaptureResult fresh = await service.CaptureAsync(Guid.NewGuid(), target).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await service.RestoreAsync(new(Guid.NewGuid(), [new(target, fresh.Snapshot!.Id)])).ConfigureAwait(true)).Outcome);
    }

    /// <summary>操作結果自体がすでに期限削除されたときも、適用がなかったとは断定しません。</summary>
    /// <returns>保存履歴がない状態での照会が実行を伴わないことを確認します。</returns>
    [Fact]
    public async Task RetiredOperationIsNotReportedAsNeverStartedAsync()
    {
        using MediaTestFiles files = new();
        SqliteRepository store = new(Path.Combine(files.Root, "state.db"));
        PeerCluster cluster = new(new(Guid.NewGuid().ToString("N"), "one", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, files.Root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync().ConfigureAwait(true);
        SnapshotService service = new(store, cluster, new WorkflowStore(store, cluster, new WorkflowCompiler(new NodeRegistry([]))));
        RuntimeParticipant state = new("value", 1);
        service.RegisterRuntime(state);
        SnapshotTarget target = new(state.Id, "one", ESnapshotKind.Runtime);
        SnapshotRecord original = (await service.CaptureAsync(Guid.NewGuid(), target).ConfigureAwait(true)).Snapshot!;
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(target, original.Id)]);
        state.Current = 10;
        Assert.Equal(EOutcome.Succeeded, (await service.RestoreAsync(request).ConfigureAwait(true)).Outcome);
        await RetireAsync(store, ERetentionCategory.OperationHistory).ConfigureAwait(true);
        Assert.Null(await service.GetRestoreOperationAsync(request.OperationId).ConfigureAwait(true));
        SnapshotRestoreResult recovered = await service.RecoverAsync(request).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, recovered.Outcome);
        Assert.Equal("Snapshot.OriginalResultExpired", recovered.Reason);
        Assert.Equal(1, state.Restores);
    }

    /// <summary>旧形式で準備した内容も確認できない場合、後から追加された候補に置き換えません。</summary>
    /// <returns>元の操作を未実行や成功に変更せず、対象を書き換えないことを確認します。</returns>
    [Fact]
    public async Task LegacyRecoveryWithoutEvidenceStaysUnknownAsync()
    {
        using MediaTestFiles files = new();
        SqliteRepository store = new(Path.Combine(files.Root, "state.db"));
        PeerCluster cluster = new(new(Guid.NewGuid().ToString("N"), "one", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, files.Root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync().ConfigureAwait(true);
        SnapshotService service = new(store, cluster, new WorkflowStore(store, cluster, new WorkflowCompiler(new NodeRegistry([]))));
        RuntimeParticipant state = new("value", 1);
        service.RegisterRuntime(state);
        SnapshotTarget target = new(state.Id, "one", ESnapshotKind.Runtime);
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(target)], DateTimeOffset.UtcNow.AddDays(1));
        ConfigurationOperationJournal journal = new(store);
        Assert.True(await journal.BeginAsync("restore", request.OperationId, request, JsonSerializer.SerializeToElement(cluster.GetPeers().ToArray())).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await service.CaptureAsync(Guid.NewGuid(), target).ConfigureAwait(true)).Result.Outcome);
        state.Current = 20;
        Assert.Equal(EOutcome.Unknown, (await service.RecoverAsync(request).ConfigureAwait(true)).Outcome);
        Assert.Equal(20, state.Current);
        Assert.Equal(0, state.Restores);
    }

    /// <summary>OS の時計は変えず、保存直後、圧縮後、保持期限後の順に保守を行います。</summary>
    /// <returns>通常の保持期間を超えた保存先です。</returns>
    private static async Task RetireAsync(IDurableRepository repository, ERetentionCategory category = ERetentionCategory.Snapshots)
    {
        using HistoryArchiveService archive = new(repository);
        DataRetentionSettings policy = new(7, null, new Dictionary<ERetentionCategory, RetentionWindow> { [category] = new(7, 30) });
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (int days in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(days)).ConfigureAwait(true);
            }
        }
    }
}
