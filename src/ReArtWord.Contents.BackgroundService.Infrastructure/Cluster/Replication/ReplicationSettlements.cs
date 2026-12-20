using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;

/// <summary>複製の確定を元の参加者へまとめて通知し、応答を確認できた操作だけを履歴保守へ戻します。</summary>
internal sealed class ReplicationSettlements(PeerCluster cluster, IDurableRepository repository, ReplicationJournal journal, TimeProvider clock)
{
    internal static string Kind => "replication.settled";
    internal static string Capability => "replication.settled.v1";
    internal static int BatchSize => 32;
    private readonly ReplicationCapabilities capabilities = new(cluster, Capability);

    /// <summary>通常の保存や生存通知を待たせず、再起動時には台帳と同時に保存した未達分から再開します。</summary>
    /// <returns>Peer の停止までの送信処理です。</returns>
    internal async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // 未確定操作の照会と同じ間隔でまとめます。確認できなかったことを理由に保護を打ち切りません。
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!journal.TakeNotification())
                {
                    continue;
                }
                try
                {
                    await FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or System.Data.Common.DbException or InvalidOperationException or InvalidDataException
                    or JsonException or System.Net.Sockets.SocketException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
                {
                    journal.Notify();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 送信途中の記録は保存済みなので、停止時に相手の復帰を待ちません。
        }
    }

    /// <summary>停止中の Peer に関係のない操作は、先に保護を解除できます。</summary>
    /// <returns>今回の送信と確認済みの記録の整理です。</returns>
    private async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DurableEntry> entries = await repository.ListAsync(ReplicationSettlement.Scope, cancellationToken).ConfigureAwait(false);
        foreach (DurableEntry[] batch in entries.Chunk(BatchSize))
        {
            ReplicationSettlement[] pending = batch.Select(Read).OfType<ReplicationSettlement>().ToArray();
            HashSet<ReplicationRelease> confirmed = pending.Select(item => item.Release).ToHashSet();
            foreach (IGrouping<(string Peer, string Host), ReplicationRelease> group in pending.SelectMany(item => item.Members
                .Select(member => (Peer: member.Key, Host: member.Value, item.Release))).GroupBy(item => (item.Peer, item.Host), item => item.Release))
            {
                PeerInfo? peer = cluster.GetPeers().FirstOrDefault(item => string.Equals(item.PeerId, group.Key.Peer, StringComparison.Ordinal)
                    && string.Equals(item.HostId, group.Key.Host, StringComparison.Ordinal) && PeerStatusRules.CanParticipate(item.Status));
                if (peer?.InstanceId == cluster.LocalInstanceId)
                {
                    continue;
                }
                if (peer is null || !await SendAsync(peer, group.ToArray(), cancellationToken).ConfigureAwait(false))
                {
                    confirmed.ExceptWith(group);
                }
            }
            if (confirmed.Count != pending.Length)
            {
                journal.Notify();
            }
            if (confirmed.Count != 0 && !await ReplicationHold.ReleaseAsync(repository, confirmed.ToArray(), true, cancellationToken).ConfigureAwait(false))
            {
                journal.Notify();
            }
        }
    }

    /// <summary>壊れた一件を別の操作の通知として扱わず、他の参加者への通知は続けます。</summary>
    /// <returns>保存した操作と全員の識別を確認できる通知です。</returns>
    private static ReplicationSettlement? Read(DurableEntry entry)
    {
        try
        {
            ReplicationSettlement? pending = entry.Value?.Json.Deserialize<ReplicationSettlement>();
            if (pending?.Release is not null && pending.Members is not null && 1 < pending.Members.Count
                && pending.Members.All(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
                && pending.Release.Matches(entry, true))
            {
                return pending;
            }
        }
        catch (JsonException)
        {
            // 確認できない通知は削除せず、元の結果も保護したままにします。
        }
        return null;
    }

    /// <summary>元と同じ Peer・ホストであることを確認した現在の実体だけに通知します。</summary>
    /// <returns>保護の解除を相手が確認したかどうかです。</returns>
    private async Task<bool> SendAsync(PeerInfo peer, ReplicationRelease[] releases, CancellationToken cancellationToken = default)
    {
        int? limit = await capabilities.LimitAsync(peer, cancellationToken).ConfigureAwait(false);
        if (limit is null)
        {
            return false;
        }

        // 旧版は準備時に保護を作らず、確定通知も解釈できません。未対応の明示応答だけを通知不要とみなします。
        if (limit == 0)
        {
            return true;
        }
        foreach (ReplicationRelease[] batch in releases.Chunk(Math.Min(limit.Value, BatchSize)))
        {
            WireMessage? response = await cluster.ExchangeAsync(Kind, peer.PeerId, peer.InstanceId, JsonSerializer.SerializeToElement(batch), cancellationToken).ConfigureAwait(false);
            if (response?.Body.ValueKind != JsonValueKind.True)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>結果を保存し直さず、元の操作と要求の指紋が一致する保護だけを解除します。</summary>
    /// <returns>再通知でも同じ解除結果を返します。</returns>
    internal async Task<JsonElement> ReceiveAsync(JsonElement body, CancellationToken cancellationToken = default)
    {
        if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0 || BatchSize < body.GetArrayLength())
        {
            return JsonSerializer.SerializeToElement(false);
        }
        ReplicationRelease[] releases = body.Deserialize<ReplicationRelease[]>()!;
        bool accepted = releases.All(item => item is not null && item.Id != Guid.Empty && !string.IsNullOrWhiteSpace(item.Fingerprint))
            && await ReplicationHold.ReleaseAsync(repository, releases, false, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(accepted);
    }
}
