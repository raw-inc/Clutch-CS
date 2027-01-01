using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Files;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.FilesTransactions;

/// <summary>全対象の応答が揃う前に保守しても、実ファイルの更新を繰り返さずに復旧できることを確認します。</summary>
[Collection("Performance")]
public sealed class FileTransactionRetentionTests
{
    /// <summary>一台の書き込み中に呼び出し元が取り消した後、双方の応答を圧縮・期限削除の対象にします。</summary>
    /// <returns>失敗時だけ補償し、予約と応答を復旧後に回収できることを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Sqlite, false, true)]
    [InlineData(EStorageBackend.Json, EStorageBackend.Json, true, true)]
    [InlineData(EStorageBackend.Json, EStorageBackend.Sqlite, false, true)]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Json, true, true)]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Sqlite, true, false)]
    public Task InterruptedExecutionSurvivesRetirementAsync(EStorageBackend receipts, EStorageBackend runtime, bool bounded, bool fail)
        => RunInterruptedAsync(receipts, runtime, bounded, fail, false);

    /// <summary>退避に失敗すると書き込み開始の通知は来ないため、実行結果で待機を終了します。</summary>
    /// <returns>両方のファイルが未実行で、退避失敗の理由と予約の解放を確認できることを検証します。</returns>
    [Fact]
    public Task CaptureFailureEndsCheckpointWithoutStartingEitherWriteAsync()
        => RunInterruptedAsync(EStorageBackend.Json, EStorageBackend.Json, true, true, true);

    /// <summary>開始前に取り消された操作や例外で終了した操作では、通知待ちの期限に置き換えません。</summary>
    /// <returns>元のキャンセルと例外がそのまま伝わることを確認します。</returns>
    [Fact]
    public async Task CheckpointDoesNotMaskOriginalFailureOrCancellationAsync()
    {
        TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource caller = new();
        await caller.CancelAsync();
        Task cancelled = FileExecutionCheckpoint.WaitAsync(signal.Task, Task.FromCanceled<FileTransactionResult>(caller.Token));
        Assert.True(cancelled.IsCompleted);
        Assert.Equal(caller.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled)).CancellationToken);
        IOException fault = new("test.prepare");
        Task failed = FileExecutionCheckpoint.WaitAsync(signal.Task, Task.FromException<FileTransactionResult>(fault));
        Assert.True(failed.IsCompleted);
        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => failed));
        Assert.False(signal.Task.IsCompleted);
    }

    /// <summary>同じ二台を使い、退避で止まる場合と、書き込みを中断して履歴整理を行う場合を比較します。</summary>
    /// <returns>中断した段階に応じた実行回数と復旧結果を検証します。</returns>
    private static async Task RunInterruptedAsync(EStorageBackend receipts, EStorageBackend runtime, bool bounded, bool fail, bool failCapture, CancellationToken cancellationToken = default)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        PersistenceOptions storage = new(receipts, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Runtime] = runtime });
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string upsert = "file.upsert";
        ControlledFileNode? delayed = null, other = null;
        FileTestPeer first = await FileTestPeer.CreateWithStorageAsync(cluster, "a", port, true, storage, node =>
        {
            if (!string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return node;
            }
            delayed = new((ICompensableFileNode)node)
            {
                FailCapture = failCapture,
                BeforeExecution = async token =>
                {
                    entered.TrySetResult();
                    await finish.Task.WaitAsync(token).ConfigureAwait(false);
                    return null;
                },
            };

            return delayed;
        }, cancellationToken: cancellationToken).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await first.Cluster.StartAsync(cancellationToken).ConfigureAwait(true);
        FileTestPeer second = await FileTestPeer.CreateWithStorageAsync(cluster, "b", port, false, storage, node =>
        {
            if (!string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return node;
            }
            other = new((ICompensableFileNode)node);
            if (fail)
            {
                other.BeforeExecution = _ => Task.FromResult<NodeResult?>(NodeResult.Failure("test.failed", "書き込み失敗"));
            }
            return other;
        }, cancellationToken: cancellationToken).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await second.Cluster.StartAsync(cancellationToken).ConfigureAwait(true);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        while (first.Cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2 || second.Cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        RemoteExecutionRequest a = await RequestAsync(first, bounded, timeout.Token).ConfigureAwait(true);
        RemoteExecutionRequest b = await RequestAsync(second, bounded, timeout.Token).ConfigureAwait(true);
        FileTransactionRequest request = new(Guid.NewGuid(), [a, b]);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task<FileTransactionResult> run = first.Transactions.ExecuteAsync(request, caller.Token);
        try
        {
            if (failCapture)
            {
                Xunit.Sdk.XunitException error = await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => FileExecutionCheckpoint.WaitAsync(entered.Task, run, timeout.Token)).ConfigureAwait(true);
                FileTransactionResult rejected = await run.ConfigureAwait(true);
                Assert.False(entered.Task.IsCompleted);
                Assert.Equal(EOutcome.NotExecuted, rejected.Outcome);
                Assert.Equal("File.PreparationFailed", rejected.Reason);
                Assert.Equal(EOutcome.Failed, rejected.Targets[0].Preparation.Outcome);
                Assert.Equal("File.CaptureFailed", rejected.Targets[0].Preparation.Reason);
                Assert.Contains("File.CaptureFailed", error.Message, StringComparison.Ordinal);
                Assert.Equal(EOutcome.Succeeded, rejected.ReservationRelease!.Outcome);
                Assert.All(rejected.Targets, target => Assert.Equal(EOutcome.NotExecuted, target.Execution.Outcome));
                Assert.Equal(0, delayed!.Executions);
                Assert.Equal(0, other!.Executions);
                Assert.Contains("File.PreparationFailed", error.Message, StringComparison.Ordinal);
                Assert.Empty((await FileReservationLedger.ReadAsync(first.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
                return;
            }
            await FileExecutionCheckpoint.WaitAsync(entered.Task, run, timeout.Token).ConfigureAwait(true);
            await FinishedAsync(first, b, timeout.Token).ConfigureAwait(true);
            await caller.CancelAsync().ConfigureAwait(true);
            FileTransactionResult interrupted = await run.ConfigureAwait(true);
            Assert.True(interrupted.Outcome == EOutcome.Unknown, FileExecutionCheckpoint.Describe(interrupted));
            FileTransactionResult recovering = (await first.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!;
            Assert.True(recovering.Outcome == EOutcome.Unknown, FileExecutionCheckpoint.Describe(recovering));
            Assert.Single((await FileReservationLedger.ReadAsync(first.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
        }
        finally
        {
            finish.TrySetResult();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        await FinishedAsync(first, a, timeout.Token).ConfigureAwait(true);
        string path = Path.Combine(first.Root, "value.txt");
        Assert.Equal("after", await File.ReadAllTextAsync(path, timeout.Token).ConfigureAwait(true));

        // 予約を保持していても、無関係な応答まで削除対象から外さないことを確かめます。
        first.Cluster.RegisterHandler("test.unrelated", (_, _) => Task.FromResult(new ClusterResponse(EOutcome.Succeeded)));
        ClusterRequest unrelated = ClusterRequest.StartDurable("test.unrelated", a.TargetPeerId, a.TargetInstanceId, TimeSpan.FromSeconds(30), NodeValue.FromObject(1));
        Assert.Equal(EOutcome.Succeeded, (await first.Cluster.RequestAsync(unrelated, timeout.Token).ConfigureAwait(true)).Outcome);
        Assert.NotNull(await first.Repository.ReadAsync("receipts:a", unrelated.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await MaintainAsync(first.Repository, now, timeout.Token).ConfigureAwait(true);
        Assert.Null(await first.Repository.ReadAsync("receipts:a", unrelated.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
        await MaintainAsync(second.Repository, now, timeout.Token).ConfigureAwait(true);
        await CheckReceiptsAsync(first.Repository, a, true).ConfigureAwait(true);
        await CheckReceiptsAsync(second.Repository, b, true).ConfigureAwait(true);
        FileTransactionResult result = (await first.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!;
        FileExecutionCheckpoint.AssertRecovered(result, fail ? EOutcome.Failed
                                                             : EOutcome.Succeeded);
        Assert.Equal(fail ? "original"
                          : "after", await File.ReadAllTextAsync(path, timeout.Token).ConfigureAwait(true));
        Assert.Empty((await FileReservationLedger.ReadAsync(first.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
        Assert.Equal(result.Outcome, (await second.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!.Outcome);
        Assert.Equal(1, delayed!.Executions);
        Assert.Equal(1, other!.Executions);
        await MaintainAsync(first.Repository, now.AddDays(33), timeout.Token).ConfigureAwait(true);
        await MaintainAsync(second.Repository, now.AddDays(33), timeout.Token).ConfigureAwait(true);
        await CheckReceiptsAsync(first.Repository, a, false).ConfigureAwait(true);
        await CheckReceiptsAsync(second.Repository, b, false).ConfigureAwait(true);
        Assert.Null(await first.Repository.ReadAsync("peer:a:file-prepared", a.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
        Assert.Null(await second.Repository.ReadAsync("peer:b:file-prepared", b.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
    }

    /// <summary>退避の失敗で本体を実行しなかった場合も、確認済みの予約解放を操作記録に残します。</summary>
    /// <returns>解放済みの操作が保持期限を過ぎても未確定扱いで残らないことを確認します。</returns>
    [Fact]
    public async Task FailedPreparationRetiresAfterReservationReleaseAsync()
    {
        string upsert = "file.upsert";
        FileTestPeer peer = await FileTestPeer.CreateAsync(Guid.NewGuid().ToString("N"), "one", LargeSynchronizationTests.Port(), true, node =>
        {
            if (string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return new ControlledFileNode((ICompensableFileNode)node) { FailCapture = true };
            }
            return node;
        }).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.Cluster.StartAsync().ConfigureAwait(true);
        RemoteExecutionRequest target = await RequestAsync(peer, false).ConfigureAwait(true);
        FileTransactionRequest request = new(Guid.NewGuid(), [target]);
        FileTransactionResult stopped = await peer.Transactions.ExecuteAsync(request).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, stopped.Outcome);
        Assert.Equal("File.PreparationFailed", stopped.Reason);
        Assert.Empty((await FileReservationLedger.ReadAsync(peer.Repository, "file:reservations").ConfigureAwait(true)).Active);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(peer.Root, "value.txt")).ConfigureAwait(true));
        await MaintainAsync(peer.Repository, DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Null(await peer.Transactions.GetOperationAsync(request.OperationId).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, stopped.ReservationRelease?.Outcome);
    }

    /// <summary>明示離脱時は補償や退避解放が済んでも、段階の応答を失うと全体の結果は未確定です。</summary>
    /// <returns>保守後に元の段階を再照会し、ファイルへの副作用を繰り返さずに完了できることを確認します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetachedPhaseIsConfirmedWithoutRepeatingItsEffectAsync(bool interruptRestore)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int restored = 0, released = 0;
        string upsert = "file.upsert";
        ControlledFileNode? controlled = null;
        FileTestPeer peer = await FileTestPeer.CreateAsync(Guid.NewGuid().ToString("N"), "one", LargeSynchronizationTests.Port(), true, node =>
        {
            if (!string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return node;
            }
            controlled = new((ICompensableFileNode)node)
            {
                BeforeExecution = _ => Task.FromResult<NodeResult?>(NodeResult.Failure("test.failed", "書き込み失敗")),
                Restored = () =>
                {
                    restored++;
                    if (interruptRestore)
                    {
                        caller.Cancel();
                    }
                },
                Released = () =>
                {
                    released++;
                    if (!interruptRestore)
                    {
                        caller.Cancel();
                    }
                },
            };

            return controlled;
        }).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        peer.Cluster.LocalDetachedExecutionAllowed = command => command.Kind.StartsWith("file.", StringComparison.Ordinal) || command.Kind is "node.execute";
        await peer.Cluster.StartAsync(timeout.Token).ConfigureAwait(true);
        await peer.Cluster.DetachAsync(timeout.Token).ConfigureAwait(true);
        RemoteExecutionRequest target = await RequestAsync(peer, false, timeout.Token).ConfigureAwait(true);
        FileTransactionRequest request = new(Guid.NewGuid(), [target]);
        FileTransactionResult pending = await peer.Transactions.ExecuteAsync(request, caller.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, pending.Outcome);
        Assert.True(caller.IsCancellationRequested);
        using DerivedIdentityScope identity = new(EDerivedIdFormat.Uuid8);
        string phase = interruptRestore ? "restore"
                                        : "release";
        Guid phaseId = FileStageClient.Identity(target.Id, phase);
        DurableEntry? record = await peer.Repository.ReadAsync("peer:one:file-requests", phaseId.ToString("N"), timeout.Token).ConfigureAwait(true);
        ClusterRequest command = record!.Value!.Json.Deserialize<ClusterRequest>()!;
        while ((await peer.Cluster.QueryRequestAsync(command, timeout.Token).ConfigureAwait(true)).Response?.Outcome != EOutcome.Succeeded)
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        await MaintainAsync(peer.Repository, DateTimeOffset.UtcNow, timeout.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await peer.Cluster.QueryRequestAsync(command, timeout.Token).ConfigureAwait(true)).Response?.Outcome);
        FileTransactionResult recovered = (await peer.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!;
        Assert.Equal(EOutcome.Failed, recovered.Outcome);
        Assert.Equal(EOutcome.Succeeded, recovered.ReservationRelease!.Outcome);
        Assert.Equal(1, controlled!.Executions);
        Assert.Equal(1, restored);
        Assert.Equal(1, released);
    }

    /// <summary>従来の実行 ID と、受付用の ID を別に発行する要求を使い分けます。</summary>
    /// <returns>実ファイルに書き込む要求です。</returns>
    internal static async Task<RemoteExecutionRequest> RequestAsync(FileTestPeer peer, bool bounded, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(peer.Root, "value.txt");
        await File.WriteAllTextAsync(path, "original", cancellationToken).ConfigureAwait(false);
        RequestAdmission admission = RequestAdmission.Start(TimeProvider.System, TimeSpan.FromMinutes(5));
        return new(Guid.NewGuid(), Guid.NewGuid(), "content", "revision", new("write", "file.upsert", JsonSerializer.SerializeToElement(new { path, failurePolicy = "rollbackAll" })),
            new Dictionary<string, NodeValue> { ["value"] = NodeValue.FromObject("after") }, peer.Cluster.LocalPeerId, peer.Cluster.LocalInstanceId, admission.ExpiresAt,
            ReceiptId: bounded ? Guid.CreateVersion7(admission.SourceNow)
                               : Guid.Empty) { Admission = admission };
    }

    /// <summary>実際の処理時間によらず、元の要求で完了結果を読み取れるまで待ちます。</summary>
    /// <returns>実行先に結果が保存された状態です。</returns>
    private static async Task FinishedAsync(FileTestPeer owner, RemoteExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ClusterRequest command = new(request.DeliveryId, "node.execute", request.TargetPeerId, request.TargetInstanceId, request.ExpiresAt, NodeValue.FromObject(request));
        while ((await owner.Cluster.QueryRequestAsync(command, cancellationToken).ConfigureAwait(false)).Response?.Value is null)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>保守の基準日だけを進め、通常の圧縮と期限削除を実行します。</summary>
    /// <returns>要求の保持期限を過ぎた保存先です。</returns>
    internal static async Task MaintainAsync(IDurableRepository store, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings policy = new(7, 30);
        foreach (int day in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(day), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>元のノードと退避の応答だけが予約中に残り、予約の解放後には整理されることを確認します。</summary>
    /// <returns>実行先の要求記録の照合です。</returns>
    internal static async Task CheckReceiptsAsync(IDurableRepository store, RemoteExecutionRequest request, bool expected)
    {
        using DerivedIdentityScope identities = new(EDerivedIdFormat.Uuid8);
        string scope = "receipts:" + request.TargetPeerId;
        foreach (Guid id in new[] { request.DeliveryId, FileStageClient.Identity(request.Id, "capture") })
        {
            DurableEntry? entry = await BoundedRequestReceipts.ReadAsync(store, scope, id).ConfigureAwait(false);
            Assert.Equal(expected, entry is not null);
        }
    }
}
