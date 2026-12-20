using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;

/// <summary>結果確定後に保護を解く相手です。通知が届く前に再起動しても、元の参加者だけに通知できます。</summary>
/// <param name="Release">確定した操作です。</param>
/// <param name="Members">保存時の Peer とホストの対応です。</param>
internal sealed record ReplicationSettlement(ReplicationRelease Release, IReadOnlyDictionary<string, string> Members)
{
    internal static string Scope => "cluster:replication-settlements";

    /// <summary>通知先は結果と同じ取引で固定します。通知が遅れても、確定した結果や新しい共有保存には影響しません。</summary>
    /// <returns>単独の保存や未確定の判断には通知を作りません。</returns>
    internal static DurableMutation[] WithResult(DurableMutation result, DurableReceipt receipt, IReadOnlyList<PeerInfo>? members)
    {
        if (members is null || members.Count <= 1 || receipt.Outcome is not (EOutcome.Succeeded or EOutcome.Failed))
        {
            return [result];
        }
        ReplicationSettlement pending = new(new(receipt.OperationId, receipt.Fingerprint), members.ToDictionary(member => member.PeerId, member => member.HostId, StringComparer.Ordinal));
        return [result, new(Scope, result.Key, null, NodeValue.FromObject(pending))];
    }
}
