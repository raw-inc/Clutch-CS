using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;

/// <summary>要求本文の保存と、ファイルを変更する要求の配送を区別します。</summary>
internal sealed class FileStageRequests(PeerCluster cluster, IDurableRepository repository, FileTransactionJournal journal)
{
    private static TimeSpan AdmissionPeriod => TimeSpan.FromMinutes(5);

    /// <summary>保存の中止が確定した段階だけを再開します。本文が既にあれば、配送済みの可能性があるので結果だけを照会します。</summary>
    /// <returns>初回の実行結果、元の実行の照会結果、または確認できなかった理由です。</returns>
    internal async Task<ClusterResponse> InvokeAsync(Guid id, string kind, PeerInfo target, NodeValue payload, FileTransactionOperation operation,
        bool abandonUnsent, CancellationToken cancellationToken = default){
        bool local = operation.Members.Count == 1 && operation.Members[0].Status == EPeerStatus.Detached;
        string scope = local ? "peer:" + cluster.LocalPeerId + ":file-requests"
                             : "file:requests";
        string key = id.ToString("N");
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(scope, key, cancellationToken).ConfigureAwait(false);
        if (conflicts.Any(item => string.Equals(item.Key, key, StringComparison.Ordinal)))
        {
            return new(EOutcome.Unknown, Reason: "File.StageRequestConflict");
        }
        FileStageSave? pending = operation.PendingSaves.GetValueOrDefault(id);
        if (entry is not null)
        {
            ClusterRequest? original = entry.Value?.Json.Deserialize<ClusterRequest>();
            if (original is null || original.Id != id || original.TargetInstanceId != target.InstanceId
                || !string.Equals(original.TargetPeerId, target.PeerId, StringComparison.Ordinal) || !string.Equals(original.Kind, kind, StringComparison.Ordinal)
                || !string.Equals(ContractJson.Hash(original.Payload), ContractJson.Hash(payload), StringComparison.Ordinal)
                || pending is not null && !string.Equals(pending.Fingerprint, ContractJson.Hash(original), StringComparison.Ordinal))
            {
                return new(EOutcome.Unknown, Reason: "File.StageMismatch");
            }
            operation.PendingSaves.Remove(id);
            return await RemoteNodeCompletion.ConfirmAsync(cluster, original, new(EOutcome.Unknown, Reason: "Cluster.ResponseUnconfirmed"), cancellationToken).ConfigureAwait(false);
        }

        // 複製開始の判断は送信元だけにあります。別の実体で記録が見えないことは未送信の証明になりません。
        if (operation.OwnerInstanceId != cluster.LocalInstanceId || !string.Equals(operation.OwnerPeerId, cluster.LocalPeerId, StringComparison.Ordinal))
        {
            return new(EOutcome.Unknown, Reason: "File.StageOwnerUnavailable");
        }
        Guid saveId = pending?.SaveId ?? FileStageClient.Identity(id, "request");
        DurableReceipt? previous = local ? await repository.ReadReceiptAsync(saveId, cancellationToken).ConfigureAwait(false)
                                         : await cluster.GetOperationAsync(saveId, cancellationToken).ConfigureAwait(false);
        if (previous is null && !local && await repository.ReadReceiptAsync(saveId, cancellationToken).ConfigureAwait(false) is not null)
        {
            // 保存先一台の結果だけでは、全台で中止できたか、既に要求を送ったかを判断できません。
            return new(EOutcome.Unknown, Reason: "File.StageDecisionMissing");
        }
        RequestClockStamp stamp = pending?.Clock ?? Start();
        DateTimeOffset deadline = stamp.SourceNow + AdmissionPeriod;
        ClusterRequest request = new(id, kind, target.PeerId, target.InstanceId, deadline, payload.Copy());
        string fingerprint = ContractJson.Hash(request);
        DurableMutation[] mutation = [new(scope, key, null, NodeValue.FromObject(request))];
        if (pending is not null && (!string.Equals(fingerprint, pending.Fingerprint, StringComparison.Ordinal)
            || stamp.InstanceId != cluster.LocalInstanceId || previous is not null
            && !string.Equals(previous.Fingerprint, RepositoryCausality.Fingerprint(mutation), StringComparison.Ordinal)))
        {
            return new(EOutcome.Unknown, Reason: "File.StageMismatch");
        }
        if (previous is not null)
        {
            // 旧版は開始記録に本文の指紋しか残しません。期限を推測して元の保存を再実行せず、
            // 全参加者の中止を確認できたときだけ、未送信の要求に対して次の保存試行を区別します。
            if (local || previous.OperationId != saveId || !await cluster.ReplicationAbort.ConfirmAbortedSaveAsync(previous, operation.Members, cancellationToken).ConfigureAwait(false))
            {
                return new(EOutcome.Unknown, Reason: previous.Reason ?? "File.StageRequestUnconfirmed");
            }
            saveId = FileStageClient.Identity(saveId, "retry");
        }
        if (await repository.IsHistoryRetiredAsync(scope, key, cancellationToken).ConfigureAwait(false)
            || await repository.HasPendingWriteAsync(scope, key, cancellationToken).ConfigureAwait(false)
            || await repository.ReadAsync(scope, key, cancellationToken).ConfigureAwait(false) is not null)
        {
            return new(EOutcome.Unknown, Reason: "File.StageRequestUnconfirmed");
        }
        if (abandonUnsent)
        {
            // 全台の退避が成立する前の中断です。復旧中に新しい退避や本体実行を開始しません。
            operation.PendingSaves.Remove(id);
            return new(EOutcome.NotExecuted, Reason: "File.NotStarted");
        }
        request = request with { Admission = cluster.AdmissionClock.Accept(stamp, deadline) };
        if (request.Admission.IsExpired)
        {
            return new(EOutcome.Unknown, Reason: "File.StageAdmissionExpired");
        }
        if (pending?.SaveId != saveId)
        {
            operation.PendingSaves[id] = new(saveId, stamp, fingerprint);
            await journal.SaveAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        DurableReceipt saved = local ? await repository.ApplyBatchAsync(saveId, mutation, cancellationToken).ConfigureAwait(false)
                                     : await cluster.ReplicateFixedAsync(saveId, mutation, operation.Members, cancellationToken).ConfigureAwait(false);
        if (saved.Outcome != EOutcome.Succeeded)
        {
            return new(EOutcome.Unknown, Reason: saved.Reason ?? "File.StageRequestUnconfirmed");
        }
        operation.PendingSaves.Remove(id);
        ClusterResponse response = await cluster.RequestAsync(request, cancellationToken).ConfigureAwait(false);
        return await RemoteNodeCompletion.ConfirmAsync(cluster, request, response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>送信元の同じ起動実体でのみ復元できる受付期限を作ります。</summary>
    /// <returns>保存をやり直す場合にも使う元の期限です。</returns>
    private RequestClockStamp Start()
    {
        RequestClockSnapshot now = cluster.AdmissionClock.Capture();
        return new(now.InstanceId, checked(now.ElapsedTicks + AdmissionPeriod.Ticks), DateTimeOffset.UtcNow);
    }
}
