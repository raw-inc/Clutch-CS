using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;

/// <summary>複製の中止判断と、元の全参加者が変更を適用していないことの確認を扱います。</summary>
internal sealed class ReplicationAbort(PeerCluster cluster, IDurableRepository repository, ReplicationJournal journal, SemaphoreSlim gate)
{
    /// <summary>準備開始だけが記録された場合は、通常の復旧巡回と同じ中止判断を先に残します。</summary>
    /// <returns>固定した全実体の中止記録を照合できた場合だけ true です。</returns>
    internal async Task<bool> ConfirmAbortedSaveAsync(DurableReceipt original, IReadOnlyList<PeerInfo> members, CancellationToken cancellationToken = default)
    {
        Guid id = original.OperationId;

        // 複製中の処理を追い越して中止しないよう、開始からコミット決定までと同じ排他で判断を読み直します。
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DurableReceipt? decision = await journal.ReadAsync(id, cancellationToken).ConfigureAwait(false);
            if (decision is null || decision.OperationId != id || string.IsNullOrEmpty(decision.Fingerprint)
                || !string.Equals(decision.Fingerprint, original.Fingerprint, StringComparison.Ordinal))
            {
                return false;
            }
            DurableEntry? record = await repository.ReadAsync("cluster:replication-members", id.ToString("N"), cancellationToken).ConfigureAwait(false);
            PeerInfo[]? targets = record?.Value?.Json.Deserialize<PeerInfo[]>();
            if (!ReplicationRecoveryProbe.ValidMembers(targets) || targets!.Length != members.Count
                || !members.Any(peer => peer.InstanceId == cluster.LocalInstanceId)
                || !targets.Select(peer => (peer.PeerId, peer.HostId, peer.InstanceId)).ToHashSet()
                    .SetEquals(members.Select(peer => (peer.PeerId, peer.HostId, peer.InstanceId))))
            {
                return false;
            }
            if (decision.Outcome == EOutcome.Unknown)
            {
                if (string.Equals(decision.Reason, ReplicationJournal.Preparing, StringComparison.Ordinal))
                {
                    decision = decision with { Reason = ReplicationJournal.AbortDecided };
                    await journal.SaveAsync(decision, cancellationToken).ConfigureAwait(false);
                }
                if (!string.Equals(decision.Reason, ReplicationJournal.AbortDecided, StringComparison.Ordinal)
                    || !await AbortTargetsAsync(new(id, []), targets, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }
            }
            else if (decision.Outcome != EOutcome.Failed)
            {
                return false;
            }
            DurableReceipt? confirmed = await ReplicationConfirmation.ReadAsync(cluster, repository, decision, targets, cancellationToken).ConfigureAwait(false);
            if (confirmed?.Outcome != EOutcome.Failed)
            {
                return false;
            }
            if (decision.Outcome == EOutcome.Unknown)
            {
                await journal.SaveResultAsync(confirmed, targets, cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>コミット未送信の操作だけを全固定対象で中止します。</summary>
    /// <returns>中止要求の確認完了。</returns>
    internal async Task<bool> AbortTargetsAsync(ReplicationRequest request, IReadOnlyList<PeerInfo> targets, CancellationToken cancellationToken = default)
    {
        bool confirmed = true;
        string aborted = "Persistence.Aborted";
        foreach (PeerInfo target in targets)
        {
            DurableReceipt? result;
            if (target.InstanceId == cluster.LocalInstanceId)
            {
                result = await repository.AbortPreparedAsync(request.Id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                WireMessage? response = await cluster.ExchangeAsync("abort", target.PeerId, target.InstanceId, JsonSerializer.SerializeToElement(new ReplicationRequest(request.Id, [])), cancellationToken).ConfigureAwait(false);
                result = response?.Body.Deserialize<DurableReceipt>();
            }
            confirmed &= string.Equals(result?.Reason, aborted, StringComparison.Ordinal);
        }
        return confirmed;
    }
}
