using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Synchronization;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;

/// <summary>UDP の受信口で参加資格を確認し、参加通知と通常の要求を分けて扱います。</summary>
internal sealed class PeerInbox(PeerCluster cluster, PeerMembership membership, PeerRecovery recovery, PeerRetirementLedger retirement,
    PeerRuntimeCapabilities runtimeCapabilities, TransientChannel transient, SyncParticipation participation, UdpTransport transport,
    Func<WireMessage, CancellationToken, Task<JsonElement>> handle, CancellationToken stopping)
{
    private readonly AsyncLocal<string?> requestAddress = new();

    /// <summary>管理要求を処理している間だけ送信元アドレスを参照できます。</summary>
    internal string? Address => requestAddress.Value;

    /// <summary>発見と実同期・実要求の配送を処理します。</summary>
    /// <returns>受信処理の完了。</returns>
    internal async Task ReceiveAsync(WireMessage message, string address, CancellationToken cancellationToken = default)
    {
        string helloKind = "hello", transientKind = "transient";
        if (!retirement.Accepts(message))
        {
            return;
        }
        if (string.Equals(message.Kind, transientKind, StringComparison.Ordinal))
        {
            await transient.DispatchAsync(message.SenderId, message.InstanceId, message.Body, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (string.Equals(message.Kind, helloKind, StringComparison.Ordinal))
        {
            PeerInfo? previous = cluster.GetPeers().FirstOrDefault(peer => string.Equals(peer.PeerId, message.SenderId, StringComparison.Ordinal));
            PeerAnnouncement? announcement = await runtimeCapabilities.ResolveAsync(message, stopping).ConfigureAwait(false);
            if (announcement is null || !membership.Observe(announcement, address)
                || !await recovery.PersistKnownAsync(cancellationToken).ConfigureAwait(false) || !membership.IsCurrent(announcement))
            {
                return;
            }
            await participation.ObserveReadyAsync(announcement, previous, stopping).ConfigureAwait(false);
            return;
        }
        requestAddress.Value = address;
        try
        {
            JsonElement result = await handle(message, stopping).ConfigureAwait(false);
            await transport.SendAsync(WireMessage.Reply(message, cluster.LocalPeerId, cluster.LocalInstanceId, result), stopping).ConfigureAwait(false);
        }
        finally
        {
            requestAddress.Value = null;
        }
    }
}
