using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>管理画面と同じ ClientHost 経由で、退役操作と元結果の照会を行います。</summary>
public sealed class PeerRetirementHttpTests
{
    /// <summary>退役前の DB を持つ Core が復帰しても、発見一覧にも参加集合にも戻しません。</summary>
    /// <returns>対象を固定した HTTP 操作、発見一覧と再起動後の確定結果です。</returns>
    [Fact]
    public async Task ClientHostRetiresAnUnavailablePeerAndReadsTheOriginalResultAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, "live", 100);
        CorePeer old = new(cluster, "old", port, false, "former");
        ClientHostProcess client = new(Path.Combine(first.DirectoryPath, "client"));
        await using ConfiguredAsyncDisposable aLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable oldLifetime = old.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable clientLifetime = client.ConfigureAwait(true);
        await first.StartAsync();
        await old.StartAsync();
        await client.StartAsync();
        using (HttpResponseMessage binding = await client.SendAsync(HttpMethod.Post, "client/network",
            new ClientNetworkBinding(first.InterfaceId, "127.0.0.1", "127.255.255.255", port)))
        {
            binding.EnsureSuccessStatusCode();
        }
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement status = await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            PeerInfo[] members = status.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
            return members.Count(peer => peer.Status == EPeerStatus.Ready) == 2
                && (await DiscoverAsync(client, cluster, token).ConfigureAwait(false)).Count(peer => peer.Status == EPeerStatus.Ready) == 2;
        });

        await old.StopAsync();
        PeerInfo? observed = null;
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement status = await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            observed = status.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!.SingleOrDefault(item => item.PeerId is "old");
            return observed?.Status == EPeerStatus.Unavailable;
        });

        PeerRetirementTarget target = new(cluster, "old", "former", observed!.InstanceId);
        using HttpResponseMessage lookup = await client.SendAsync(HttpMethod.Post, "api/cluster/retire/preview", target, cluster, "a", Guid.NewGuid());
        lookup.EnsureSuccessStatusCode();
        PeerRetirementPreview plan = Assert.IsType<PeerRetirementPreview>(await lookup.Content.ReadFromJsonAsync<PeerRetirementPreview>(ContractJson.Options));
        Guid id = Guid.NewGuid();
        PeerRetirementRequest command = new(id, target, Assert.IsType<string>(plan.Confirmation));
        using HttpResponseMessage response = await client.SendAsync(HttpMethod.Post, "api/v2/cluster/retire", command, cluster, "a", id);
        response.EnsureSuccessStatusCode();
        PeerRetirementResult applied = Assert.IsType<PeerRetirementResult>(await response.Content.ReadFromJsonAsync<PeerRetirementResult>(ContractJson.Options));
        Assert.True(applied.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(applied));
        using HttpResponseMessage query = await client.SendAsync(HttpMethod.Get, "api/cluster/retire/operations/" + id, clusterId: cluster, peerId: "a");
        query.EnsureSuccessStatusCode();
        Assert.Equal(applied, await query.Content.ReadFromJsonAsync<PeerRetirementResult>(ContractJson.Options));

        old.StartProcess();
        Infrastructure.Persistence.IDurableRepository previous = await HistoryRetentionFixture.OpenAsync(old, "old");
        await CorePeer.WaitAsync(async token => await previous.ReadAsync("peer:old:retired:" + cluster, id.ToString("N"), token).ConfigureAwait(false) is not null);
        await CorePeer.WaitAsync(async token =>
            (await DiscoverAsync(client, cluster, token).ConfigureAwait(false)) is [{ PeerId: "a", Status: EPeerStatus.Ready }]);
        await first.StopAsync();
        await first.StartAsync();
        Assert.Equal(applied, await first.GetAsync<PeerRetirementResult>("cluster.retire.status", id.ToString()));
    }

    /// <summary>接続先一覧をほかのクラスタの同名 Peer と混同しないようにします。</summary>
    /// <returns>指定クラスタの発見結果です。</returns>
    private static async Task<IReadOnlyList<PeerInfo>> DiscoverAsync(ClientHostProcess client, string cluster, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await client.SendAsync(HttpMethod.Get, "client/clusters", cancellationToken: cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        DiscoveredCluster[]? clusters = await response.Content.ReadFromJsonAsync<DiscoveredCluster[]>(ClientObservationJson.Options, cancellationToken).ConfigureAwait(false);
        return clusters?.SingleOrDefault(item => string.Equals(item.ClusterId, cluster, StringComparison.Ordinal))?.Peers ?? [];
    }
}
