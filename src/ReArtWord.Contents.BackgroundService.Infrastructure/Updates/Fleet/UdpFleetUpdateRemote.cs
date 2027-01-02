using System.Text.Json;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Fleet;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Observers;
using ReArtWord.Contents.BackgroundService.Runtime.Updates;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Fleet;

/// <summary>選択したネットワーク経由で、CoreServiceの稼働状態を照会し、Updaterへ更新を依頼します。</summary>
public sealed class UdpFleetUpdateRemote(Func<string, string, UdpObserver?> findObserver, Func<IReadOnlyList<DiscoveredCluster>> getClusters) : IFleetUpdateRemote
{
    private static readonly JsonSerializerOptions healthOptions = new(ContractJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    /// <summary>停止中のピアも過半数の判定に含めるため、CoreServiceの所属情報を取得します。</summary>
    /// <returns>応答したCoreServiceが保持する所属ピアの一覧。</returns>
    // 抑制理由: 過半数の判定前に、一回の応答として所属集合全体を固定する必要があります。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW160", Justification = "所属集合を一回のsnapshotで検証してから停止可否を判定します。")]
    public async Task<IReadOnlyList<PeerInfo>?> MembersAsync(FleetUpdateTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            UdpObserver? observer = findObserver(target.ClusterId, target.Peer.PeerId);
            if (observer is null || observer.CaptureBindingStatus().Binding != target.Binding)
            {
                return null;
            }
            ManagementReply reply = await observer.InspectAsync(new(Guid.NewGuid(), target.ClusterId, target.Peer.PeerId, target.Peer.InstanceId,
                DateTimeOffset.UtcNow.AddSeconds(4), "status", null), timeout.Token).ConfigureAwait(false);
            Membership? status = reply.Value?.Json.Deserialize<Membership>(healthOptions);
            if (reply.Outcome != EOutcome.Succeeded || status?.InstanceId != target.Peer.InstanceId || status.Peers is null
                || !string.Equals(status.ClusterId, target.ClusterId, StringComparison.Ordinal) || !string.Equals(status.PeerId, target.Peer.PeerId, StringComparison.Ordinal)
                || !status.Peers.Any(peer => string.Equals(peer.PeerId, target.Peer.PeerId, StringComparison.Ordinal)))
            {
                return null;
            }
            return status.Peers.DistinctBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>応答元のPCとネットワークが更新計画に一致することを確認し、稼働状態を取得します。</summary>
    /// <returns>取得した稼働状態。対象を特定できない場合はnull。</returns>
    public async Task<FleetPeerObservation?> ObserveAsync(FleetUpdateTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            PeerInfo[] peers = getClusters().Where(cluster => string.Equals(cluster.ClusterId, target.ClusterId, StringComparison.Ordinal))
                .SelectMany(cluster => cluster.Peers).Where(peer => string.Equals(peer.PeerId, target.Peer.PeerId, StringComparison.Ordinal)).ToArray();
            if (peers.Length != 1 || !string.Equals(peers[0].HostId, target.Peer.HostId, StringComparison.Ordinal)
                || TimeSpan.FromSeconds(15) < peers[0].AgeAt(DateTimeOffset.UtcNow))
            {
                return null;
            }
            UdpObserver? observer = findObserver(target.ClusterId, target.Peer.PeerId);
            if (observer is null || observer.CaptureBindingStatus().Binding != target.Binding)
            {
                return null;
            }
            PeerInfo peer = peers[0];
            ManagementReply reply = await observer.InspectAsync(new(Guid.NewGuid(), target.ClusterId, peer.PeerId, peer.InstanceId,
                DateTimeOffset.UtcNow.AddSeconds(4), "health", null), timeout.Token).ConfigureAwait(false);
            return ReadObservation(reply, target.ClusterId, peer);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>対象の実体を照合し、初期設定の保存前や保守中の Peer は更新可能な台数に含めません。</summary>
    /// <returns>更新対象の稼働状態。応答元を確認できない場合は null。</returns>
    internal static FleetPeerObservation? ReadObservation(ManagementReply reply, string clusterId, PeerInfo peer)
    {
        Health? health = reply.Value?.Json.Deserialize<Health>(healthOptions);
        if (reply.Outcome != EOutcome.Succeeded || health?.InstanceId != peer.InstanceId
            || !string.Equals(health.PeerId, peer.PeerId, StringComparison.Ordinal) || !string.Equals(health.ClusterId, clusterId, StringComparison.Ordinal))
        {
            return null;
        }
        return new(peer, health.Ready && health.Status == EPeerStatus.Ready && health.Maintenance is null, health.BuildVersion);
    }

    /// <summary>送信元のCoreの有無にかかわらず、TCP転送を優先します。</summary>
    /// <returns>選択したネットワークとCoreServiceへの更新用通信。</returns>
    public IUpdatePeerTransport Create(ClusterUpdateRequest request, FleetUpdateTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(request);
        PeerInfo? source = getClusters().Where(cluster => string.Equals(cluster.ClusterId, target.ClusterId, StringComparison.Ordinal))
            .SelectMany(cluster => cluster.Peers).FirstOrDefault(peer => string.Equals(peer.Address, target.Binding.BindAddress, StringComparison.Ordinal));
        ClusterUpdateJob job = new(request, new Dictionary<string, Guid>(StringComparer.Ordinal) { [target.Peer.PeerId] = target.Peer.InstanceId },
            target.Binding, target.ClusterId, string.Empty, "json", source?.PeerId ?? "clienthost");
        return new UdpUpdatePeerTransport(job);
    }

    /// <summary>health応答のうち、稼働判定に使用する項目。</summary>
    private sealed record Health(string ClusterId, string PeerId, Guid InstanceId, EPeerStatus Status, bool Ready, string? BuildVersion, JsonElement? Maintenance);

    /// <summary>status応答に含まれるクラスターの所属情報。</summary>
    private sealed record Membership(string ClusterId, string PeerId, Guid InstanceId, IReadOnlyList<PeerInfo> Peers);
}
