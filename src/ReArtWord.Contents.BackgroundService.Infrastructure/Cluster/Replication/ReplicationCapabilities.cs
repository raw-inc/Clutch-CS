using System.Collections.Concurrent;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;

/// <summary>起動実体ごとに複製要求の受け入れ上限を確認し、未確認対象へ新形式を送りません。</summary>
internal sealed class ReplicationCapabilities(PeerCluster cluster, string capability)
{
    private readonly ConcurrentDictionary<string, Observation> observations = new(StringComparer.Ordinal);

    /// <summary>対応の有無は起動実体ごとに記憶し、応答がない場合は次回改めて問い合わせます。</summary>
    /// <returns>受け入れ上限です。明示的な未対応は 0、確認できなかった場合は null です。</returns>
    internal async Task<int?> LimitAsync(PeerInfo peer, CancellationToken cancellationToken = default)
    {
        if (observations.TryGetValue(peer.PeerId, out Observation? known) && known.InstanceId == peer.InstanceId)
        {
            return known.Limit;
        }
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        ClusterRequest request = new(Guid.NewGuid(), capability, peer.PeerId, peer.InstanceId, DateTimeOffset.UtcNow.AddSeconds(2), NodeValue.Null);
        try
        {
            WireMessage? reply = await cluster.ExchangeAsync("inspect", peer.PeerId, peer.InstanceId, JsonSerializer.SerializeToElement(request), timeout.Token).ConfigureAwait(false);
            ClusterResponse? response = reply?.Body.Deserialize<ClusterResponse>();
            int? maximum = null;
            if (response?.Outcome == EOutcome.Succeeded && response.Value?.Json.ValueKind == JsonValueKind.Number && response.Value.Json.TryGetInt32(out int supported) && 0 < supported)
            {
                maximum = supported;
            }
            string unavailable = "Cluster.InspectionTargetUnavailable";
            if (response?.Outcome == EOutcome.NotExecuted && string.Equals(response.Reason, unavailable, StringComparison.Ordinal))
            {
                maximum = 0;
            }
            if (maximum is { } value)
            {
                if (observations.Count < 1024 || observations.ContainsKey(peer.PeerId))
                {
                    observations[peer.PeerId] = new(peer.InstanceId, value);
                }
                return value;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 通信途絶だけで旧版と判定すると、必要な確定通知を失います。
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or JsonException)
        {
            // 確認に失敗した起動実体はキャッシュに登録しません。
        }
        return null;
    }

    /// <summary>大きな本文を持たない、固定実体の能力確認です。</summary>
    private sealed record Observation(Guid InstanceId, int Limit);
}
