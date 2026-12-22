using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;

/// <summary>複製開始時に固定した全参加者の結果を、操作 ID、要求内容、確定した版と値で照合します。</summary>
internal static class ReplicationConfirmation
{
    /// <summary>再参加時に現在版が既に一致していると、元の保存結果が再送されるとは限りません。</summary>
    /// <returns>保存済みの競合を現在版と照合した結果です。準備中の操作は確定しません。</returns>
    internal static ValueTask<DurableReceipt?> ReadStoredAsync(IDurableRepository repository, Guid operationId, CancellationToken cancellationToken = default)
        => repository is RoutedRepository routed ? routed.ReadReceiptAsync(operationId, confirmCommit: true, cancellationToken)
                                                 : repository.ReadReceiptAsync(operationId, cancellationToken);

    /// <summary>停止した実体の復帰後も、同じ Peer・ホストに対して結果だけを問い合わせます。</summary>
    /// <returns>全員が同じ結果を確定していなければ null です。</returns>
    internal static async ValueTask<DurableReceipt?> ReadAsync(PeerCluster cluster, IDurableRepository repository, DurableReceipt known,
        IReadOnlyList<PeerInfo> fixedMembers, CancellationToken cancellationToken = default){
        Guid operationId = known.OperationId;
        DurableReceipt? confirmed = null;
        bool? succeeded = null;
        string abortedReason = "Persistence.Aborted";
        foreach (PeerInfo original in fixedMembers)
        {
            PeerInfo? current = cluster.GetPeers().FirstOrDefault(peer => string.Equals(peer.PeerId, original.PeerId, StringComparison.Ordinal)
                && string.Equals(peer.HostId, original.HostId, StringComparison.Ordinal) && PeerStatusRules.CanParticipate(peer.Status));
            if (current is null)
            {
                return null;
            }
            DurableReceipt? receipt;
            if (current.InstanceId == cluster.LocalInstanceId)
            {
                receipt = await ReadStoredAsync(repository, operationId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                WireMessage? reply = await cluster.ExchangeAsync("query", current.PeerId, current.InstanceId, JsonSerializer.SerializeToElement(new ReplicationRequest(operationId, [])), cancellationToken).ConfigureAwait(false);
                receipt = reply?.Body.Deserialize<DurableReceipt>();
            }
            bool success = receipt?.OperationId == operationId && receipt.Outcome == EOutcome.Succeeded && string.Equals(receipt.Fingerprint, known.Fingerprint, StringComparison.Ordinal);
            bool aborted = receipt?.OperationId == operationId && receipt.Outcome == EOutcome.Failed && string.Equals(receipt.Reason, abortedReason, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(receipt.Fingerprint) || string.Equals(receipt.Fingerprint, known.Fingerprint, StringComparison.Ordinal));
            if ((!success && !aborted) || succeeded.HasValue && succeeded.Value != success
                || success && confirmed is not null && !string.Equals(ContractJson.Hash(confirmed.Entries), ContractJson.Hash(receipt!.Entries), StringComparison.Ordinal))
            {
                return null;
            }
            succeeded = success;
            confirmed = receipt;
        }
        if (succeeded == false)
        {
            return new(operationId, known.Fingerprint, EOutcome.Failed, [], abortedReason);
        }
        return confirmed;
    }
}
