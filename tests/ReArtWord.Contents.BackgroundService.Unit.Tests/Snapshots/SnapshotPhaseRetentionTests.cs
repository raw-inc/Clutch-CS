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
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Snapshots;

/// <summary>元のスナップショットが残っていても、別の保持期間で各段階の結果を失う場合を検証します。</summary>
[Collection("Performance")]
public sealed class SnapshotPhaseRetentionTests
{
    /// <summary>適用済みの応答を受け取る前に中断し、要求履歴と複製結果の両方を削除します。</summary>
    /// <returns>実処理を繰り返さず、反映結果に従って完了または補償し、次の復元が可能になることを確認します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReconcileAfterBothJournalsExpireAsync(bool json, bool compensate)
    {
        using MediaTestFiles files = new();
        IDurableRepository firstStore = Open(files.Root, "first", json), secondStore = Open(files.Root, "second", json);
        ClusterOptions options = new(Guid.NewGuid().ToString("N"), "first", "host", "127.0.0.1", "127.255.255.255", LargeSynchronizationTests.Port(), 1, true, files.Root);
        PeerCluster first = new(options, firstStore) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        PeerCluster second = new(options with { PeerId = "second", NewCluster = false }, secondStore) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        SnapshotService service = new(firstStore, first, Store(firstStore, first));
        SnapshotService targetService = new(secondStore, second, Store(secondStore, second));
        RuntimeParticipant state = new("value", 1);
        targetService.RegisterRuntime(state);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(1));
        await first.StartAsync(deadline.Token).ConfigureAwait(true);
        await second.StartAsync(deadline.Token).ConfigureAwait(true);
        while (first.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2 || second.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, deadline.Token).ConfigureAwait(true);
        }
        SnapshotTarget target = new(state.Id, "second", ESnapshotKind.Runtime);
        SnapshotRecord source = (await service.CaptureAsync(new SnapshotCaptureRequest(Guid.NewGuid(), target, true), deadline.Token).ConfigureAwait(true)).Snapshot!;
        state.Current = 10;
        if (compensate)
        {
            state.FailValue = 1;
        }
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(target, source.Id)]);
        await InterruptAsync(service, request, state, deadline.Token).ConfigureAwait(true);
        Guid apply = Phase(request.OperationId, target, "apply"), backup = Phase(request.OperationId, target, "backup");
        string key = apply.ToString("N");
        DurableEntry sent = (await firstStore.ReadAsync("cluster:snapshot-requests", key, deadline.Token).ConfigureAwait(true))!;
        ClusterRequest original = sent.Value!.Json.Deserialize<ClusterRequest>(ContractJson.Options)!;
        while ((await first.QueryRequestAsync(original, deadline.Token).ConfigureAwait(true)).Response is null)
        {
            await Task.Delay(20, deadline.Token).ConfigureAwait(true);
        }
        Assert.Equal(1, state.Current);
        await Task.WhenAll(RetireAsync(firstStore), RetireAsync(secondStore)).ConfigureAwait(true);
        Assert.Null(await secondStore.ReadAsync("receipts:second", key, deadline.Token).ConfigureAwait(true));
        Assert.Null(await firstStore.ReadAsync("cluster:operations", backup.ToString("N"), deadline.Token).ConfigureAwait(true));
        Assert.NotNull(await firstStore.ReadAsync("snapshots", source.Id, deadline.Token).ConfigureAwait(true));
        SnapshotRestoreResult recovered = await service.RecoverAsync(request, deadline.Token).ConfigureAwait(true);
        if (compensate)
        {
            Assert.Equal(EOutcome.Failed, recovered.Outcome);
            Assert.Equal(EOutcome.Succeeded, Assert.Single(recovered.Targets).Compensation.Outcome);
            Assert.Equal(10, state.Current);
            Assert.Equal(2, state.Restores);
        }
        else
        {
            Assert.Equal(EOutcome.Succeeded, recovered.Outcome);
            Assert.Equal(1, state.Current);
            Assert.Equal(1, state.Restores);
        }
        int calls = state.Restores;
        Assert.Equal(recovered.Outcome, (await service.RecoverAsync(request, deadline.Token).ConfigureAwait(true)).Outcome);
        Assert.Equal(calls, state.Restores);
        state.FailValue = null;
        Assert.Equal(EOutcome.Succeeded, (await service.RestoreAsync(request with { OperationId = Guid.NewGuid() }, deadline.Token).ConfigureAwait(true)).Outcome);
        await RetireAsync(firstStore, 35).ConfigureAwait(true);
        Assert.Null(await service.GetRestoreOperationAsync(request.OperationId, deadline.Token).ConfigureAwait(true));
    }

    /// <summary>編集保護を持つ設定と、適用中に応答を失うランタイム状態を一緒に復元します。</summary>
    /// <returns>無関係な編集を拒否せず、保守後も元の退避内容を確認して保護を解除できます。</returns>
    [Fact]
    public async Task ConfigurationProtectionEndsOnlyAfterConfirmationAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository repository = Open(files.Root, "local", false);
        PeerCluster peer = new(new(Guid.NewGuid().ToString("N"), "one", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, files.Root), repository) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        WorkflowStore workflows = Store(repository, peer);
        SnapshotService service = new(repository, peer, workflows);
        RuntimeParticipant state = new("value", 1);
        service.RegisterRuntime(state);
        WorkflowDefinition original = new("demo", "original", [], []);
        WorkflowSaveResult saved = await workflows.SaveAsync(new(Guid.NewGuid(), original, null)).ConfigureAwait(true);
        SnapshotTarget configuration = new(original.Id, "one", ESnapshotKind.Configuration), runtime = new(state.Id, "one", ESnapshotKind.Runtime);
        SnapshotRecord definition = (await service.CaptureAsync(new SnapshotCaptureRequest(Guid.NewGuid(), configuration, true)).ConfigureAwait(true)).Snapshot!;
        SnapshotRecord value = (await service.CaptureAsync(new SnapshotCaptureRequest(Guid.NewGuid(), runtime, true)).ConfigureAwait(true)).Snapshot!;
        await workflows.SaveAsync(new(Guid.NewGuid(), original with { Name = "changed" }, saved.Revision)).ConfigureAwait(true);
        state.Current = 10;
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(configuration, definition.Id), new(runtime, value.Id)]);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(1));
        await InterruptAsync(service, request, state, deadline.Token).ConfigureAwait(true);
        Assert.Single(await service.GetEditLocksAsync().ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await workflows.SaveAsync(new(Guid.NewGuid(), new("other", "independent", [], []), null)).ConfigureAwait(true)).Shared.Outcome);
        await RetireAsync(repository).ConfigureAwait(true);

        // 元の対象と同じ ID でも、退避した内容の照合に失敗したら解除も再適用もしません。
        string scope = "cluster:configuration-operations:restore", key = request.OperationId.ToString("N");
        DurableEntry entry = (await repository.ReadAsync(scope, key).ConfigureAwait(true))!;
        ConfigurationOperation operation = entry.Value!.Json.Deserialize<ConfigurationOperation>()!;
        SnapshotRestoreProgress progress = operation.RestoreProgress!;
        Dictionary<Guid, string> invalid = new(progress.Backups) { [Phase(request.OperationId, runtime, "backup")] = ContractJson.Hash(NodeValue.FromObject(99)) };
        NodeValue mismatched = NodeValue.FromObject(operation with { RestoreProgress = progress with { Backups = invalid } });
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(), [new(scope, key, entry.Version, mismatched)]).ConfigureAwait(true)).Outcome);
        Assert.Equal("Snapshot.BackupUnconfirmed", (await service.RecoverAsync(request, deadline.Token).ConfigureAwait(true)).Reason);
        Assert.Single(await service.GetEditLocksAsync().ConfigureAwait(true));
        Assert.Equal(1, state.Restores);
        DurableEntry latest = (await repository.ReadAsync(scope, key).ConfigureAwait(true))!;
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(), [new(scope, key, latest.Version, entry.Value)]).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await service.RecoverAsync(request, deadline.Token).ConfigureAwait(true)).Outcome);
        Assert.Equal("original", (await workflows.GetAsync("demo").ConfigureAwait(true))!.Definition.Name);
        Assert.Equal(1, state.Restores);
        Assert.Empty(await service.GetEditLocksAsync().ConfigureAwait(true));
        Assert.False(service.IsConfigurationLocked("demo"));
    }

    /// <summary>先の復元が保護を解除した直後に中断しても、次の復元が持つ保護を解除しません。</summary>
    /// <returns>両方の処理の適用回数と、解除の取り違えがないことを確認します。</returns>
    [Fact]
    public async Task LostReleaseAcknowledgementDoesNotReleaseANewerOperationAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository repository = Open(files.Root, "one", false);
        PeerCluster peer = new(new(Guid.NewGuid().ToString("N"), "one", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, files.Root), repository) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        SnapshotService service = new(repository, peer, Store(repository, peer));
        RuntimeParticipant state = new("value", 1);
        service.RegisterRuntime(state);
        SnapshotTarget target = new(state.Id, "one", ESnapshotKind.Runtime);
        SnapshotRecord source = (await service.CaptureAsync(new SnapshotCaptureRequest(Guid.NewGuid(), target, true)).ConfigureAwait(true)).Snapshot!;
        SnapshotRestoreRequest first = new(Guid.NewGuid(), [new(target, source.Id)]);
        state.Current = 10;
        SnapshotRestoreResult completed = await service.RestoreAsync(first).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, completed.Outcome);

        // 解放直前の進捗は保存済みで、完了応答だけが記録されなかった状態に戻します。
        string scope = "cluster:configuration-operations:restore", key = first.OperationId.ToString("N");
        DurableEntry entry = (await repository.ReadAsync(scope, key).ConfigureAwait(true))!;
        ConfigurationOperation original = entry.Value!.Json.Deserialize<ConfigurationOperation>()!;
        SnapshotRestoreResult interrupted = completed with { Outcome = EOutcome.Unknown, Reason = "Snapshot.ReleaseUnconfirmed" };
        NodeValue pending = NodeValue.FromObject(original with { Result = JsonSerializer.SerializeToElement(interrupted) });
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(), [new(scope, key, entry.Version, pending)]).ConfigureAwait(true)).Outcome);
        await RetireAsync(repository).ConfigureAwait(true);
        string release = Phase(first.OperationId, target, "release").ToString("N");
        Assert.Null(await repository.ReadAsync("receipts:one", release).ConfigureAwait(true));

        SnapshotRestoreRequest second = first with { OperationId = Guid.NewGuid() };
        state.Current = 20;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await InterruptAsync(service, second, state, timeout.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await service.RecoverAsync(first, timeout.Token).ConfigureAwait(true)).Outcome);
        SnapshotRestoreResult competing = await service.RestoreAsync(first with { OperationId = Guid.NewGuid() }, timeout.Token).ConfigureAwait(true);
        Assert.Equal("Snapshot.ScopeLocked", competing.Reason);
        Assert.Equal(EOutcome.Succeeded, (await service.RecoverAsync(second, timeout.Token).ConfigureAwait(true)).Outcome);
        Assert.Equal(2, state.Restores);
    }

    /// <summary>時間差ではなく、対象が実際に適用を開始した時点で呼び出し元だけを取り消します。</summary>
    /// <returns>対象では適用が終了し、呼び出し元には未確認の結果が残った状態です。</returns>
    private static async Task InterruptAsync(SnapshotService service, SnapshotRestoreRequest request, RuntimeParticipant state, CancellationToken cancellationToken = default)
    {
        int initial = state.Restores;
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        state.RestoreWait = finish.Task;
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<SnapshotRestoreResult> restore = service.RestoreAsync(request, caller.Token);
        try
        {
            while (state.Restores == initial && !restore.IsCompleted)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(true);
            }
            Assert.Equal(initial + 1, state.Restores);
            Assert.Equal(EOutcome.Unknown, (await service.RecoverAsync(request, cancellationToken).ConfigureAwait(true)).Outcome);
            await caller.CancelAsync().ConfigureAwait(true);
            Assert.Equal(EOutcome.Unknown, (await restore.ConfigureAwait(true)).Outcome);
        }
        finally
        {
            finish.TrySetResult();
            await restore.ConfigureAwait(true);
        }
    }

    /// <summary>同じ要求で実際に送った段階の ID を取得します。</summary>
    /// <returns>履歴の削除を検査するための操作 ID です。</returns>
    private static Guid Phase(Guid id, SnapshotTarget target, string phase)
        => WorkflowStore.PhaseId(id, ContractJson.Hash(new { target, phase }), EDerivedIdFormat.Uuid8);

    /// <summary>保存版と有効版を別々に確認するためのワークフロー保存先です。</summary>
    /// <returns>有効化した定義を参照できます。</returns>
    private static WorkflowStore Store(IDurableRepository repository, PeerCluster cluster)
    {
        Dictionary<string, CompiledWorkflow> active = new(StringComparer.Ordinal);
        return new WorkflowStore(repository, cluster, new WorkflowCompiler(new NodeRegistry([])))
        {
            GetEffective = id => active.GetValueOrDefault(id),
            ActivateHandler = (workflow, _) =>
            {
                active[workflow.Definition.Id] = workflow;
                return Task.FromResult(new ConfigurationPhaseResult(EOutcome.Succeeded));
            },
        };
    }

    /// <summary>試験ごとに独立したファイルを使います。</summary>
    /// <returns>指定した保存媒体です。</returns>
    private static IDurableRepository Open(string root, string name, bool json)
    {
        if (json)
        {
            return new JsonFileRepository(Path.Combine(root, name + ".json"));
        }
        return new SqliteRepository(Path.Combine(root, name + ".db"));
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
}
