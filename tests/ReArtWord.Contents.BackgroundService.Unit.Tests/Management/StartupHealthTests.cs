using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.CoreService.Management;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Fleet;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Management;

/// <summary>初期設定を書き込むためのクラスタ参加と、再起動できる状態を区別します。</summary>
public sealed class StartupHealthTests
{
    /// <summary>新規作成時は、初期設定を保存する前に導入成功を返さないことを確認します。</summary>
    /// <returns>初期設定の保存前後に取得した通常照会と一括照会の検証です。</returns>
    [Theory]
    [InlineData("health")]
    [InlineData("dashboard.current")]
    public async Task StartupRequiresPersistentSettingsEvenWhenParticipatingAsync(string operation)
    {
        using Media.MediaTestFiles files = new();
        using UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        socket.Close();
        ManagementTestPeer peer = new(files.Root, Guid.NewGuid().ToString("N"), "peer", port, true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(false);
        await peer.Runtime.Maintenance.LoadAsync();
        await peer.Cluster.StartAsync();

        Assert.Null(peer.Runtime.Operational.Capture());
        JsonElement provisional = await ReadHealthAsync(peer, operation);
        Assert.Equal(EPeerStatus.Ready, provisional.GetProperty("status").Deserialize<EPeerStatus>(ContractJson.Options));
        Assert.True(provisional.GetProperty("participating").GetBoolean());
        Assert.False(provisional.GetProperty("ready").GetBoolean());

        Assert.Equal(EOutcome.Succeeded, (await peer.Runtime.Readiness.InitializeOperationalAsync(true)).Outcome);
        Assert.NotNull(peer.Runtime.Operational.Capture());
        JsonElement confirmed = await ReadHealthAsync(peer, operation);
        Assert.True(confirmed.GetProperty("ready").GetBoolean());
        Assert.Equal(provisional.GetProperty("instanceId").GetGuid(), confirmed.GetProperty("instanceId").GetGuid());
    }

    /// <summary>Fleet Update は参加状態が Ready でも、導入未完了または保守中の Peer を稼働台数から除きます。</summary>
    [Theory]
    [InlineData(EPeerStatus.Ready, false, false, false)]
    [InlineData(EPeerStatus.Ready, true, false, true)]
    [InlineData(EPeerStatus.Ready, true, true, false)]
    [InlineData(EPeerStatus.Unavailable, true, false, false)]
    public void FleetCountsOnlyConfirmedPeersOutsideMaintenance(EPeerStatus status, bool ready, bool maintaining, bool expected)
    {
        const string clusterId = "cluster";
        Guid instanceId = Guid.NewGuid();
        PeerInfo peer = new("peer", instanceId, "host", "127.0.0.1", 5000, EPeerStatus.Ready, 1, null, DateTimeOffset.UtcNow);
        object? maintenance = null;
        if (maintaining)
        {
            maintenance = new { reason = "update" };
        }
        ManagementReply reply = new(EOutcome.Succeeded, ContractJson.ToValue(new
        {
            clusterId, peer.PeerId, instanceId, status, ready, maintenance, buildVersion = "1.0",
        }));

        FleetPeerObservation observed = Assert.IsType<FleetPeerObservation>(UdpFleetUpdateRemote.ReadObservation(reply, clusterId, peer));
        Assert.Equal(expected, observed.Ready);
        Assert.Null(UdpFleetUpdateRemote.ReadObservation(reply, clusterId, peer with { InstanceId = Guid.NewGuid() }));
    }

    /// <summary>導入確認と Dashboard が利用する管理操作を実行します。</summary>
    /// <returns>応答に含まれる稼働状態です。</returns>
    internal static async Task<JsonElement> ReadHealthAsync(ManagementTestPeer peer, string operation)
    {
        ManagementRegistry registry = new();
        CoreManagement.Register(registry, peer.Runtime, new SessionTestLog());
        ManagementCommand command = ManagementCommand.Start(Guid.NewGuid(), peer.Runtime.Configuration.Cluster.Id,
            peer.Cluster.LocalPeerId, peer.Cluster.LocalInstanceId, peer.Runtime.Configuration.Cluster.RequestTimeout, operation, null);
        ManagementReply reply = await registry.ExecuteAsync(command).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, reply.Outcome);
        JsonElement body = reply.Value!.Json;
        const string single = "health";
        if (string.Equals(operation, single, StringComparison.Ordinal))
        {
            return body;
        }
        return body.GetProperty(single);
    }
}
