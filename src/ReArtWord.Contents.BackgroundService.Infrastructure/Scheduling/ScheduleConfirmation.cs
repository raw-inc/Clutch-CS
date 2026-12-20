using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;

/// <summary>予定の保存結果を照合し、旧形式で確定履歴だけが失われた場合に限り、現在の値を再確定します。</summary>
internal sealed class ScheduleConfirmation(PeerCluster cluster, IDurableRepository repository)
{
    private readonly ReplicatedEntryConfirmation confirmation = new(cluster, repository);

    /// <summary>保存済みの値を読み取れない場合に、空の索引や未登録の入力を返さないようにします。</summary>
    /// <returns>確認できた値です。未登録と読み取り失敗は、呼び出し元が保存行の有無で区別します。</returns>
    internal static T? ReadValue<T>(DurableEntry entry) where T : class
    {
        try
        {
            return entry.Value?.Json.Deserialize<T>(ContractJson.Options);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>完了した入力の本文が未取得または期限切れでも、確定した位置だけを照合できれば次の予定を判断できます。</summary>
    /// <returns>元の操作を確認できたか、確定履歴が期限切れか、どちらでもない未確認状態かです。</returns>
    internal async ValueTask<ReplicatedEntryConfirmation.EConfirmation> InspectAsync(DurableEntry entry, Guid operation, IReadOnlyList<PeerInfo> members, bool local, CancellationToken cancellationToken = default)
    {
        if (operation == Guid.Empty || !ReplicationRecoveryProbe.ValidMembers(members) || !local && members.Count == 0)
        {
            return ReplicatedEntryConfirmation.EConfirmation.Unconfirmed;
        }
        DurableReceipt? receipt = await confirmation.ReadResultAsync(operation, members, local, cancellationToken).ConfigureAwait(false);
        ReplicatedEntryConfirmation.EConfirmation state = ReplicatedEntryConfirmation.Inspect(entry, operation, receipt);
        if ((state == ReplicatedEntryConfirmation.EConfirmation.Expired || Persistence.Recovery.RecoveryRecordLedger.IsPending(receipt, operation))
            && CurrentOperationHistory.IsCursor(entry.Scope)
            && await ScheduleCursorEvidence.MatchesAsync(repository, entry, operation, cancellationToken).ConfigureAwait(false) is bool matches)
        {
            return matches ? ReplicatedEntryConfirmation.EConfirmation.Confirmed
                           : ReplicatedEntryConfirmation.EConfirmation.Unconfirmed;
        }
        return state;
    }

    /// <summary>履歴の期限切れ自体は成功の証拠ではありません。元の保存版が残り、参加者を減らさずに同じ値を比較更新できる場合だけ採用します。</summary>
    /// <returns>新しい操作で確定した記録です。別版への更新や予約があれば上書きしません。</returns>
    internal async ValueTask<DurableEntry?> RenewAsync(DurableEntry entry, Guid operation, IReadOnlyList<PeerInfo> previous, bool local,
        Func<Guid, IReadOnlyList<PeerInfo>, NodeValue> renew, CancellationToken cancellationToken = default){
        string expected = operation.ToString("N");
        if (!string.Equals(entry.Version, expected, StringComparison.Ordinal) || entry.MergedVersions is not null
            || await repository.HasPendingWriteAsync(entry.Scope, entry.Key, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        PeerInfo[] peers = cluster.GetPeers().ToArray();
        PeerInfo[] members = peers.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).ToArray();
        if (local)
        {
            members = peers.Where(peer => peer.InstanceId == cluster.LocalInstanceId && peer.Status == EPeerStatus.Detached).ToArray();
            if (members.Length != 1)
            {
                return null;
            }
        }
        else
        {
            if (!members.Any(peer => peer.InstanceId == cluster.LocalInstanceId))
            {
                return null;
            }
            if (previous.Any(old => !members.Any(peer => string.Equals(peer.PeerId, old.PeerId, StringComparison.Ordinal)
                && string.Equals(peer.HostId, old.HostId, StringComparison.Ordinal))))
            {
                // 再起動で実体 ID は変わります。元の Peer が揃うまでは、一部の PC だけで古い版を確定し直しません。
                throw new ScheduleStateException("schedule.confirmationPeersUnavailable");
            }
        }

        // 元の予約や配送処理を再送せず、読み取った一行だけを同じ内容で確定します。
        Guid id = Guid.NewGuid();
        DurableMutation mutation = new(entry.Scope, entry.Key, entry.Version, renew(id, members));
        DurableReceipt receipt;
        if (local)
        {
            receipt = await repository.ApplyBatchAsync(id, [mutation], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            receipt = await cluster.ReplicateFixedAsync(id, [mutation], members, cancellationToken).ConfigureAwait(false);
        }
        if (receipt.Outcome == EOutcome.Succeeded)
        {
            return receipt.Entries.Single();
        }
        return null;
    }
}
