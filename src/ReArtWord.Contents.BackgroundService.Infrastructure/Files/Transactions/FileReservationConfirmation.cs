using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;

/// <summary>取得した予約を、保存結果または取得時の参加者全員の現役台帳で確認します。</summary>
internal sealed class FileReservationConfirmation(PeerCluster cluster, IDurableRepository repository, FileReservationCoordinator coordinator)
{
    /// <summary>予約を取り直さずに、各参加者の共有台帳だけを調べます。</summary>
    internal static string Inspection => "file.gate.held";

    /// <summary>独立運転中の予約は別の台帳にあり、他の Peer からは確認できません。</summary>
    /// <returns>要求された予約と台帳の内容が一致する場合だけ成功します。</returns>
    internal async Task<ClusterResponse> InspectAsync(ClusterRequest command, CancellationToken cancellationToken = default)
    {
        Probe probe = command.Payload.Json.Deserialize<Probe>() ?? throw new InvalidDataException("予約の照会条件がありません。");
        if (await coordinator.HoldsAsync(false, probe.Id, probe.Fingerprint, cancellationToken).ConfigureAwait(false))
        {
            return new(EOutcome.Succeeded);
        }
        return new(EOutcome.Unknown, Reason: "File.ReservationUnconfirmed");
    }

    /// <summary>未確定の複製には元の確認手順を使い、履歴が残っていない場合だけ現役台帳を照合します。</summary>
    /// <returns>取得済み、または元の失敗・未確認の結果です。</returns>
    internal async Task<ClusterResponse> ConfirmAsync(ClusterRequest command, CancellationToken cancellationToken = default)
    {
        FileLease lease = command.Payload.Json.Deserialize<FileLease>() ?? throw new InvalidDataException("予約がありません。");
        DurableReceipt? receipt = lease.LocalOnly ? await repository.ReadReceiptAsync(lease.ReservationId, cancellationToken).ConfigureAwait(false)
                                                  : await cluster.ConfirmReplicationAsync(lease.ReservationId, lease.Members, cancellationToken).ConfigureAwait(false);
        FileLeaseResult result = new(receipt?.Outcome ?? EOutcome.Unknown, lease, receipt?.Reason);
        if (receipt is null || string.Equals(receipt.Reason, RepositoryHistoryGuard.ExpiredReason, StringComparison.Ordinal))
        {
            if (await AllHoldAsync(lease, cancellationToken).ConfigureAwait(false))
            {
                result = new(EOutcome.Succeeded, lease);
            }
        }
        else if (receipt.Outcome == EOutcome.Succeeded && !Matches(receipt, lease))
        {
            result = new(EOutcome.Unknown, lease, "File.LeaseOwnerMismatch");
        }
        return new(result.Outcome, NodeValue.FromObject(result), result.Reason);
    }

    /// <summary>取得操作の結果を別の所有実体やファイル範囲の予約に流用しません。</summary>
    /// <returns>取得時に保存したスロット、または旧形式の一覧に同じ予約があるかどうかです。</returns>
    private static bool Matches(DurableReceipt receipt, FileLease lease)
    {
        string scope = FileReservationLedger.Scope(lease.OwnerPeerId, lease.LocalOnly), slots = scope + ":slots";
        foreach (DurableEntry entry in receipt.Entries)
        {
            if (entry.Value?.Json.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            JsonElement value = entry.Value.Json;
            if (string.Equals(entry.Scope, scope, StringComparison.Ordinal) && value.TryGetProperty(lease.Id.ToString(), out JsonElement legacy))
            {
                value = legacy;
            }
            else if (!string.Equals(entry.Scope, slots, StringComparison.Ordinal))
            {
                continue;
            }
            if (value.Deserialize<FileLease>() is { } saved && saved.Id == lease.Id)
            {
                return receipt.OperationId == lease.ReservationId && string.Equals(ContractJson.Hash(saved), ContractJson.Hash(lease), StringComparison.Ordinal);
            }
        }
        return false;
    }

    /// <summary>一台だけに保存された途中の予約を、全員が取得済みと誤認しないようにします。</summary>
    /// <returns>元の全員の台帳に、取得 ID・所有実体・対象範囲まで同じ予約が残っているかどうかです。</returns>
    private async Task<bool> AllHoldAsync(FileLease lease, CancellationToken cancellationToken = default)
    {
        if (lease.Id == Guid.Empty || lease.ReservationId == Guid.Empty || lease.OwnerInstanceId == Guid.Empty
            || !lease.Members.Any(peer => peer.InstanceId == lease.OwnerInstanceId && string.Equals(peer.PeerId, lease.OwnerPeerId, StringComparison.Ordinal))
            || !lease.Members.Any(peer => peer.InstanceId == lease.Coordinator.InstanceId && string.Equals(peer.PeerId, cluster.LocalPeerId, StringComparison.Ordinal)))
        {
            return false;
        }
        string fingerprint = ContractJson.Hash(lease);
        if (!await coordinator.HoldsAsync(lease.LocalOnly, lease.Id, fingerprint, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        if (lease.LocalOnly)
        {
            return lease.Members.Count == 1 && string.Equals(lease.OwnerPeerId, cluster.LocalPeerId, StringComparison.Ordinal);
        }

        // 再起動後は同じ Peer・Host の新しい実体に照会します。比較する予約の所有実体は取得当時のままです。
        NodeValue query = NodeValue.FromObject(new Probe(lease.Id, fingerprint));
        foreach (PeerInfo original in lease.Members)
        {
            PeerInfo? current = cluster.GetPeers().FirstOrDefault(peer => PeerStatusRules.CanParticipate(peer.Status)
                && string.Equals(peer.PeerId, original.PeerId, StringComparison.Ordinal) && string.Equals(peer.HostId, original.HostId, StringComparison.Ordinal));
            if (current is null)
            {
                return false;
            }
            if (current.InstanceId != cluster.LocalInstanceId)
            {
                ClusterRequest request = new(Guid.NewGuid(), Inspection, current.PeerId, current.InstanceId, DateTimeOffset.UtcNow.AddSeconds(30), query);
                if ((await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false)).Outcome != EOutcome.Succeeded)
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>予約の本文を各参加者へ送り直す代わりに、照合に必要な値だけを送ります。</summary>
    private sealed record Probe(Guid Id, string Fingerprint);
}
