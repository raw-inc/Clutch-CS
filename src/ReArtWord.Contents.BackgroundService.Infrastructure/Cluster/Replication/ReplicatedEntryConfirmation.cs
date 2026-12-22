using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;

/// <summary>読み取った共有値を、その値を確定した操作の記録と照合します。</summary>
internal sealed class ReplicatedEntryConfirmation(PeerCluster cluster, IDurableRepository repository)
{
    /// <summary>操作元では全員の確認結果を、受信先では取込済みの同じ確定結果を確認します。</summary>
    /// <returns>指定内容を使用できる保存証拠があるか。競合解消で版だけが変わった場合も内容を照合します。</returns>
    internal async ValueTask<bool> CheckAsync(DurableEntry expected, Guid operationId, IReadOnlyList<PeerInfo> members, bool local,
        CancellationToken cancellationToken = default)
        => await InspectAsync(expected, operationId, members, local, cancellationToken).ConfigureAwait(false) == EConfirmation.Confirmed;

    /// <summary>削除済みの操作には再照会できる本文がありません。応答待ちや記録の欠落とは区別して返します。</summary>
    /// <returns>指定した値の確定状態です。期限切れは成功を意味しません。</returns>
    internal async ValueTask<EConfirmation> InspectAsync(DurableEntry expected, Guid operationId, IReadOnlyList<PeerInfo> members, bool local,
        CancellationToken cancellationToken = default){
        DurableReceipt? receipt = await ReadResultAsync(operationId, members, local, cancellationToken).ConfigureAwait(false);
        return Inspect(expected, operationId, receipt);
    }

    /// <summary>操作元の複製結果を優先し、保存先では同じ操作の受領記録を読み取ります。</summary>
    /// <returns>再確認後の結果、または記録がなければ null です。</returns>
    internal async ValueTask<DurableReceipt?> ReadResultAsync(Guid operationId, IReadOnlyList<PeerInfo> members, bool local, CancellationToken cancellationToken = default)
    {
        DurableReceipt? receipt = null;
        if (!local)
        {
            receipt = await cluster.GetOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (receipt?.Outcome == EOutcome.Unknown && !Expired(receipt, operationId))
            {
                receipt = await cluster.ConfirmReplicationAsync(operationId, members, cancellationToken).ConfigureAwait(false);
            }
        }
        return receipt ?? await ReplicationConfirmation.ReadStoredAsync(repository, operationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>操作の成功だけでなく、確認対象のキーと内容が保存時と一致するかを判定します。</summary>
    /// <returns>一致した確定結果と、履歴が使えない場合を区別します。</returns>
    internal static EConfirmation Inspect(DurableEntry expected, Guid operationId, DurableReceipt? receipt)
    {
        if (Expired(receipt, operationId))
        {
            return EConfirmation.Expired;
        }
        if (Persistence.Recovery.RecoveryRecordLedger.IsPending(receipt, operationId))
        {
            return EConfirmation.HistoryPending;
        }
        if (receipt?.Outcome == EOutcome.Succeeded && receipt.OperationId == operationId && receipt.Entries.Any(entry => string.Equals(entry.Scope, expected.Scope, StringComparison.Ordinal)
            && string.Equals(entry.Key, expected.Key, StringComparison.Ordinal)
            && string.Equals(ContractJson.Hash(entry.Value), ContractJson.Hash(expected.Value), StringComparison.Ordinal)))
        {
            return EConfirmation.Confirmed;
        }
        return EConfirmation.Unconfirmed;
    }

    /// <summary>保守が返す、対象操作の本文を削除済みと示す結果だけを認めます。</summary>
    /// <returns>期限切れの記録かどうかです。</returns>
    private static bool Expired(DurableReceipt? receipt, Guid operationId)
        => receipt is { Outcome: EOutcome.Unknown, Entries.Count: 0 } && receipt.OperationId == operationId
            && string.Equals(receipt.Reason, RepositoryHistoryGuard.ExpiredReason, StringComparison.Ordinal);

    /// <summary>現在値を使えるか、操作記録が期限切れかを区別します。</summary>
    internal enum EConfirmation
    {
        Unconfirmed,
        HistoryPending,
        Confirmed,
        Expired,
    }
}
