using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>相手が通信不能か、分断した側でまだ動いているかを、別々の管理ポートに分けて検証します。</summary>
public sealed class PeerRetirementPartitionTests
{
    /// <summary>A と B は C を退役させられますが、切断中の C と D の稼働には介入しません。</summary>
    /// <returns>再合流した D が決定を引き継ぐことと、C の古い参加記録を復活させないことの確認です。</returns>
    [Fact]
    public async Task ApplyRetirementToAnotherRunningPartitionOnRejoinAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int[] ports = CorePeer.AvailableUdpPorts(2);
        CorePeer a = new(cluster, "a", ports[0], true, "host-a", 100);
        CorePeer b = new(cluster, "b", ports[0], false, "host-b", 90);
        CorePeer c = new(cluster, "c", ports[0], false, "host-c");
        CorePeer d = new(cluster, "d", ports[0], false, "host-d");
        await using ConfiguredAsyncDisposable lifetimeA = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeB = b.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeC = c.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeD = d.ConfigureAwait(true);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        await d.StartAsync();
        foreach (CorePeer member in new[] { a, b, c, d })
        {
            await CorePeer.WaitAsync(async token => (await PeersAsync(member, token).ConfigureAwait(false)).Count(peer => peer.Status == EPeerStatus.Ready) == 4);
        }
        await c.StopAsync();
        await d.StopAsync();

        // 同じ試験用 DB を別ポートで起動し、別の Coordinator で稼働する分断側を作ります。
        CorePeer isolatedC = new(cluster, "c", ports[1], false, "host-c");
        CorePeer isolatedD = new(cluster, "d", ports[1], false, "host-d");
        await using ConfiguredAsyncDisposable splitC = isolatedC.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable splitD = isolatedD.ConfigureAwait(true);
        await isolatedC.StartAsync();
        await isolatedD.StartAsync();

        // 片側の通信断判定が先に済んでも、もう一台の観測結果で退役を拒否することがあります。
        // 両方のグループで分断前の参加情報が更新されてから、確定できるケースを検証します。
        foreach (CorePeer member in new[] { a, b, isolatedC, isolatedD })
        {
            await CorePeer.WaitAsync(async token =>
            {
                PeerInfo[] observed = await PeersAsync(member, token).ConfigureAwait(false);
                return observed.Count(item => item.Status == EPeerStatus.Ready) == 2
                    && observed.Count(item => item.Status == EPeerStatus.Unavailable) == 2;
            });
        }
        PeerInfo previous = (await PeersAsync(a)).Single(item => item.PeerId is "c");
        PeerRetirementTarget target = new(cluster, "c", "host-c", previous.InstanceId);
        PeerRetirementPreview preview = await a.GetAsync<PeerRetirementPreview>("cluster.retire.preview", target);
        Assert.Equal(["a", "b"], preview.Members);
        PeerRetirementRequest request = new(Guid.NewGuid(), target, Assert.IsType<string>(preview.Confirmation));
        PeerRetirementResult result = await a.PostAsync<PeerRetirementResult>("cluster.retire", request);
        Assert.Equal(EOutcome.Succeeded, result.Outcome);
        Assert.Contains(await PeersAsync(isolatedD), item => item.PeerId is "c" && item.Status == EPeerStatus.Ready);
        await isolatedD.StopAsync();

        CorePeer resumed = new(cluster, "d", ports[0], false, "host-d");
        await using ConfiguredAsyncDisposable rejoined = resumed.ConfigureAwait(true);
        await resumed.StartAsync();
        await CorePeer.WaitAsync(async token =>
        {
            PeerInfo[] members = await PeersAsync(resumed, token).ConfigureAwait(false);
            return members.Length == 3 && members.All(item => item.Status == EPeerStatus.Ready && item.PeerId is not "c");
        });

        Assert.Equal(result, await resumed.GetAsync<PeerRetirementResult>("cluster.retire.status", request.OperationId.ToString()));
    }

    /// <summary>接続先の Core が認識している実際の参加状態を読み取ります。</summary>
    /// <returns>停止中の既知 Peer を含む一覧です。</returns>
    private static async Task<PeerInfo[]> PeersAsync(CorePeer peer, CancellationToken cancellationToken = default)
        => (await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false)).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
}
