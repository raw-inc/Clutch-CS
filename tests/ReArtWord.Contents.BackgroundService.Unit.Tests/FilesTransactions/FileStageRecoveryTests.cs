using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Files;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.FilesTransactions;

/// <summary>要求の保存が中断した場合と、配送後に応答だけを失った場合とを分けて検証します。</summary>
[Collection("Performance")]
public sealed class FileStageRecoveryTests
{
    /// <summary>開始記録だけが残っても、元の書き込みをやり直さずに補償と予約解放を終えます。</summary>
    /// <returns>元の要求の一回性、退避資材と予約の解放、履歴保護の終了を確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Json, EStorageBackend.Json, "restore", "a")]
    [InlineData(EStorageBackend.Json, EStorageBackend.Json, "release", "b")]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Sqlite, "restore", "b")]
    [InlineData(EStorageBackend.Json, EStorageBackend.Sqlite, "release", "a")]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Json, "capture", "b")]
    public Task InterruptedSaveDoesNotReplayFileChangesAsync(EStorageBackend receipts, EStorageBackend runtime, string phase, string target)
        => ExerciseAsync(receipts, runtime, phase, target, Fault.Save);

    /// <summary>相手が処理を終えた直後に待機を取り消し、元の応答だけで復旧できることを確認します。</summary>
    /// <returns>補償と退避解放のいずれも実行が一回であることを確認します。</returns>
    [Theory]
    [InlineData("restore")]
    [InlineData("release")]
    public Task LostResponseIsQueriedWithoutResendingAsync(string phase)
        => ExerciseAsync(EStorageBackend.Sqlite, EStorageBackend.Sqlite, phase, "b", Fault.Response);

    /// <summary>開始記録で止まった旧版と、確定判断後で止まった保存を区別します。</summary>
    /// <returns>中止できない保存や期限が切れた要求では予約を残します。</returns>
    [Theory]
    [InlineData(nameof(Fault.Legacy))]
    [InlineData(nameof(Fault.CommitDecided))]
    [InlineData(nameof(Fault.Expired))]
    public Task OnlyUnsentSavesCanResumeAsync(string fault)
        => ExerciseAsync(EStorageBackend.Sqlite, EStorageBackend.Json, "restore", "b", Enum.Parse<Fault>(fault));

    /// <summary>送信元と実行先で別の保存先を使用し、指定した境界だけで一度中断します。</summary>
    /// <returns>復旧後の実ファイルと、両参加者に残った予約および操作履歴を検査します。</returns>
    private static async Task ExerciseAsync(EStorageBackend receipts, EStorageBackend runtime, string phase, string target, Fault fault)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int remoteRestores = 0, remoteReleases = 0;
        bool restore = phase is "restore", release = phase is "release";
        string cluster = Guid.NewGuid().ToString("N"), upsert = "file.upsert";
        int port = LargeSynchronizationTests.Port(), restored = 0, released = 0;
        List<ClusterRequest> attempts = [];
        PersistenceOptions storage = new(receipts, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Runtime] = runtime });
        ControlledFileNode? left = null, right = null;
        FileTestPeer first = await FileTestPeer.CreateWithStorageAsync(cluster, "a", port, true, storage, node =>
        {
            if (!string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return node;
            }
            left = new((ICompensableFileNode)node) { Restored = () => restored++, Released = () => released++ };
            return left;
        }, inner => new FailingRepository(inner)
        {
            Stamping = changes =>
            {
                string scope = "file:requests", kind = "file.transaction." + phase;
                if (changes is [{ Value: { } value } change] && string.Equals(change.Scope, scope, StringComparison.Ordinal)
                    && value.Json.Deserialize<ClusterRequest>() is { } stage && string.Equals(stage.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(stage.TargetPeerId, target, StringComparison.Ordinal))
                {
                    attempts.Add(stage);
                    if (attempts.Count == 1 && fault != Fault.Response)
                    {
                        throw new IOException("test: interrupted after replication start");
                    }
                }
            },
        }, timeout.Token).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable leftLifetime = first.ConfigureAwait(true);
        await first.Cluster.StartAsync(timeout.Token).ConfigureAwait(true);
        FileTestPeer second = await FileTestPeer.CreateWithStorageAsync(cluster, "b", port, false, storage, node =>
        {
            if (!string.Equals(node.Descriptor.Type, upsert, StringComparison.Ordinal))
            {
                return node;
            }
            right = new((ICompensableFileNode)node)
            {
                BeforeExecution = _ => Task.FromResult<NodeResult?>(NodeResult.Failure("test.failed", "書込み失敗")),
                Restored = () =>
                {
                    remoteRestores++;
                    if (fault == Fault.Response && restore)
                    {
                        caller.Cancel();
                    }
                },
                Released = () =>
                {
                    remoteReleases++;
                    if (fault == Fault.Response && release)
                    {
                        caller.Cancel();
                    }
                },
            };

            return right;
        }, cancellationToken: timeout.Token).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable rightLifetime = second.ConfigureAwait(true);
        await second.Cluster.StartAsync(timeout.Token).ConfigureAwait(true);
        while (first.Cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2 || second.Cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(true);
        }
        RemoteExecutionRequest a = await FileTransactionRetentionTests.RequestAsync(first, true, timeout.Token).ConfigureAwait(true);
        RemoteExecutionRequest b = await FileTransactionRetentionTests.RequestAsync(second, true, timeout.Token).ConfigureAwait(true);
        FileTransactionRequest request = new(Guid.NewGuid(), [a, b]);
        FileTransactionResult interrupted = await first.Transactions.ExecuteAsync(request, caller.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, interrupted.Outcome);
        ClusterRequest stageRequest = Assert.Single(attempts);
        using DerivedIdentityScope identities = new(EDerivedIdFormat.Uuid8);
        Guid saveId = FileStageClient.Identity(stageRequest.Id, "request");
        if (fault == Fault.Response)
        {
            Assert.True(caller.IsCancellationRequested);
            while ((await first.Cluster.QueryRequestAsync(stageRequest, timeout.Token).ConfigureAwait(true)).Response?.Outcome != EOutcome.Succeeded)
            {
                await Task.Delay(20, timeout.Token).ConfigureAwait(true);
            }
        }
        else
        {
            Assert.Equal(EOutcome.Unknown, (await first.Cluster.GetOperationAsync(saveId, timeout.Token).ConfigureAwait(true))!.Outcome);
            Assert.Null(await first.Repository.ReadAsync("file:requests", stageRequest.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
            Assert.Null(await second.Repository.ReadAsync("file:requests", stageRequest.Id.ToString("N"), timeout.Token).ConfigureAwait(true));
            if (fault != Fault.Save)
            {
                await ArrangeSaveAsync(first, request.OperationId, stageRequest.Id, saveId, fault, timeout.Token).ConfigureAwait(true);
            }
        }
        Assert.Single((await FileReservationLedger.ReadAsync(first.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
        FileTransactionResult recovered = (await first.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!;
        if (fault is Fault.CommitDecided or Fault.Expired)
        {
            Assert.Equal(EOutcome.Unknown, recovered.Outcome);
            Assert.Equal(fault == Fault.Expired ? "File.StageAdmissionExpired"
                                                : "Replication.RequiredAcknowledgementMissing", recovered.Targets[1].Compensation.Reason);
            Assert.Equal("b", recovered.Targets[1].Compensation.PeerId);
            Assert.Equal(stageRequest.Id, recovered.Targets[1].Compensation.OperationId);
            Assert.Single(attempts);
            Assert.Equal(0, remoteRestores);
            Assert.Equal(0, remoteReleases);
            Assert.Single((await FileReservationLedger.ReadAsync(first.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
            return;
        }
        bool preparing = phase is "capture";
        Assert.Equal(preparing ? EOutcome.NotExecuted
                               : EOutcome.Failed, recovered.Outcome);
        Assert.Equal(EOutcome.Succeeded, recovered.ReservationRelease!.Outcome);
        if (fault != Fault.Response)
        {
            Assert.Equal("Persistence.Aborted", (await first.Cluster.GetOperationAsync(saveId, timeout.Token).ConfigureAwait(true))!.Reason);
        }
        if (preparing)
        {
            Assert.Single(attempts);
            Assert.Equal(0, restored);
        }
        else
        {
            if (fault == Fault.Response)
            {
                Assert.Single(attempts);
            }
            else
            {
                Assert.Equal(2, attempts.Count);
                Assert.Equal(stageRequest.Id, attempts[1].Id);
                if (fault != Fault.Legacy)
                {
                    Assert.Equal(stageRequest.ExpiresAt, attempts[1].ExpiresAt);
                }
            }
            Assert.Equal(1, remoteRestores);
            Assert.Equal(1, remoteReleases);
            Assert.Equal(1, restored);
            Assert.All(recovered.Targets, item => Assert.Equal(EOutcome.Succeeded, item.Compensation.Outcome));
        }
        Assert.Equal(1, released);
        Assert.Equal(preparing ? 0
                               : 1, left!.Executions);
        Assert.Equal(left.Executions, right!.Executions);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(first.Root, "value.txt"), timeout.Token).ConfigureAwait(true));
        Assert.Equal(recovered.Outcome, (await second.Transactions.RecoverAsync(request.OperationId, timeout.Token).ConfigureAwait(true))!.Outcome);
        foreach (FileTestPeer peer in new[] { first, second })
        {
            Assert.Empty((await FileReservationLedger.ReadAsync(peer.Repository, "file:reservations", timeout.Token).ConfigureAwait(true)).Active);
            await FileTransactionRetentionTests.MaintainAsync(peer.Repository, DateTimeOffset.UtcNow, timeout.Token).ConfigureAwait(true);
        }
        await FileTransactionRetentionTests.CheckReceiptsAsync(first.Repository, a, false).ConfigureAwait(true);
        await FileTransactionRetentionTests.CheckReceiptsAsync(second.Repository, b, false).ConfigureAwait(true);
    }

    /// <summary>旧版に記録のない項目、時計の期限切れ、コミット決定直後の中断を個別に再現します。</summary>
    /// <returns>再起動時に読み取る台帳への保存を待ちます。</returns>
    private static async Task ArrangeSaveAsync(FileTestPeer peer, Guid transaction, Guid stage, Guid save, Fault fault, CancellationToken cancellationToken)
    {
        if (fault == Fault.CommitDecided)
        {
            ReplicationJournal decisions = new(peer.Repository);
            DurableReceipt previous = (await decisions.ReadAsync(save, cancellationToken).ConfigureAwait(false))!;
            await decisions.SaveAsync(previous with { Reason = ReplicationJournal.CommitDecided }, cancellationToken).ConfigureAwait(false);
        }
        if (fault is Fault.Legacy or Fault.Expired)
        {
            FileTransactionJournal journal = new(peer.Repository, peer.Cluster);
            FileTransactionOperation operation = (await journal.ReadAsync(transaction, cancellationToken).ConfigureAwait(false))!;
            if (fault == Fault.Legacy)
            {
                operation.PendingSaves.Clear();
            }
            else
            {
                FileStageSave pending = operation.PendingSaves[stage];
                operation.PendingSaves[stage] = pending with { Clock = pending.Clock with { StartByTicks = 0 } };
            }
            await journal.SaveAsync(operation, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>中断位置と復旧前の記録です。</summary>
    private enum Fault
    {
        /// <summary>要求が未保存です。</summary>
        Save,

        /// <summary>実行後の応答が届きません。</summary>
        Response,

        /// <summary>旧版の開始記録しか残っていません。</summary>
        Legacy,

        /// <summary>コミットを決定済みです。</summary>
        CommitDecided,

        /// <summary>元の受付時間を過ぎています。</summary>
        Expired,
    }
}
