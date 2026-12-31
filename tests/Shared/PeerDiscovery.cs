using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>管理要求を送る Observer が、宛先の起動実体を観測したか確認します。</summary>
internal static class PeerDiscovery
{
    /// <summary>別のクラスタの同名 Peer や、再起動前の通知を宛先の確認に使わないようにします。</summary>
    /// <returns>指定した起動実体の観測結果。未受信なら null です。</returns>
    internal static PeerInfo? FindInstance(this IReadOnlyList<DiscoveredCluster> clusters, string clusterId, string peerId, Guid instanceId)
        => clusters.Where(cluster => string.Equals(cluster.ClusterId, clusterId, StringComparison.Ordinal))
            .SelectMany(cluster => cluster.Peers)
            .FirstOrDefault(peer => string.Equals(peer.PeerId, peerId, StringComparison.Ordinal) && peer.InstanceId == instanceId);

    /// <summary>発見待ちや照会の失敗時に、要求の宛先と実際に届いた通知を比較できます。</summary>
    /// <returns>クラスタ別の Peer 名、起動実体と参加状態です。</returns>
    internal static string DescribePeers(this IReadOnlyList<DiscoveredCluster> clusters)
        => string.Join(", ", clusters.SelectMany(cluster => cluster.Peers.Select(peer => $"{cluster.ClusterId}/{peer.PeerId}/{peer.InstanceId:N}={peer.Status}")));
}
