using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ReArtWord.Contents.BackgroundService.Client.Management;
using ReArtWord.Contents.BackgroundService.Client.Overview.Telemetry;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.ClientHost.Networking;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Overview;
using ReArtWord.Contents.BackgroundService.Contracts.Observability;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>同じページの要求を時計の異なる二つの ClientHost が処理する構成を再現します。</summary>
public sealed class DashboardResponseClockTests
{
    /// <summary>先行要求が遅れて到着した場合も、各確認の期限はその応答だけで決まります。</summary>
    /// <returns>6 クラスタ、24 Peer の取得時と再描画時の確認件数です。</returns>
    [Theory]
    [InlineData(2400, false)]
    [InlineData(2400, true)]
    [InlineData(-2400, true)]
    [InlineData(0, false)]
    public async Task BatchesKeepTheirOwnConfirmationAndSampleAgeAsync(int difference, bool reverse)
    {
        ObservationClock browser = new(), a = new(), b = new();
        b.Adjust(TimeSpan.FromMilliseconds(difference));
        ClientResponseClock first = new(a), second = new(b);
        DiscoveredCluster[] clusters = Enumerable.Range(0, 6).Select(index => Cluster(index, a)).ToArray();
        TaskCompletionSource last = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ClientHttpHandler handler = new(async (request, token) =>
        {
            string discovery = "/client/clusters", unrelated = "/unrelated";
            if (string.Equals(request.RequestUri!.AbsolutePath, discovery, StringComparison.Ordinal))
            {
                return Reply(request, first, clusters);
            }
            if (string.Equals(request.RequestUri.AbsolutePath, unrelated, StringComparison.Ordinal))
            {
                return Reply(request, second, true);
            }
            DashboardSnapshotQuery[] queries = (await request.Content!.ReadFromJsonAsync<DashboardSnapshotQuery[]>(ContractJson.Options, token).ConfigureAwait(false))!;
            Assert.Equal(4, queries.Length);
            int batch = int.Parse(queries[0].ClusterId, System.Globalization.CultureInfo.InvariantCulture);
            bool other = 0 < batch && batch < 5;
            DateTimeOffset now = (other ? b
                                        : a).GetUtcNow();
            DashboardPeerSnapshot[] data = clusters[batch].Peers.Select((peer, index) =>
            {
                int age = batch == 1 || batch == 2 && index == 0 ? 2200
                                                                 : 2600;
                return Snapshot(clusters[batch].ClusterId, peer, now.AddMilliseconds(-age));
            }).ToArray();
            if (batch == 4 && reverse)
            {
                await last.Task.WaitAsync(token).ConfigureAwait(false);
            }
            else if (batch == 5)
            {
                last.TrySetResult();
            }
            else if (batch == 1)
            {
                data = data.Select(snapshot => snapshot with { Samples = [], SampleSeries = DashboardSampleSeries.Encode(snapshot.Samples) }).ToArray();
            }
            return Reply(request, other ? second
                                        : first, data);
        });

        using HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost/") };
        ManagementApi api = new(client, new(browser));
        AllClustersTelemetry overview = new(api);
        await overview.RefreshAsync();
        int Verified() => overview.Clusters.Sum(cluster => overview.Health(cluster, api.UtcNow).Verified);
        Assert.Equal(24, Verified());
        DiscoveredCluster firstCluster = overview.Clusters[0];
        Assert.Equal("Needs attention", overview.Health(firstCluster with { CoordinatorCandidates = ["0", "1"] }, api.UtcNow).State);
        Assert.Equal("Unconfirmed", overview.Health(firstCluster with { CoordinatorCandidates = [] }, api.UtcNow).State);
        _ = await api.GetAsync<bool>("/unrelated");
        Assert.Equal(24, Verified());
        browser.Advance(TimeSpan.FromSeconds(12));
        Assert.Equal(24, Verified());
        Assert.All(overview.Peers, item => Assert.False(DashboardMetrics.IsStale(item.Peer.Latest, api.UtcNow)));
        browser.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(5, Verified());
        browser.Advance(TimeSpan.FromMilliseconds(301));
        Assert.Equal(0, Verified());
        Assert.All(overview.Peers, item => Assert.True(DashboardMetrics.IsStale(item.Peer.Latest, api.UtcNow)));
    }

    /// <summary>HTTP 往復を含む期限と、照合不能な応答を Ready にしない境界を確認します。</summary>
    /// <returns>別の応答で時刻を補わず、経過時間を明示したときだけ日時補正の影響を受けません。</returns>
    [Theory]
    [InlineData(14000, 1000, false, false, true)]
    [InlineData(14000, 1001, false, false, false)]
    [InlineData(14000, 0, true, false, false)]
    [InlineData(-1, 0, false, false, false)]
    [InlineData(null, 0, false, false, false)]
    [InlineData(null, 0, false, true, false)]
    public async Task OnlyMatchingObservationsConfirmHealthAsync(int? milliseconds, int delay, bool mismatch, bool missingClock, bool fresh)
    {
        ObservationClock browser = new();
        ClientResponseClock origin = new(browser);
        DiscoveredCluster cluster = Cluster(0, browser);
        PeerInfo peer = cluster.Peers[0];
        HttpResponseMessage Read(HttpRequestMessage request)
        {
            DateTimeOffset at = browser.GetUtcNow().AddSeconds(1);
            DashboardPeerSnapshot snapshot = Snapshot(cluster.ClusterId, peer, at) with { ConfirmationAgeTicks = milliseconds * TimeSpan.TicksPerMillisecond };
            HttpResponseMessage response = Reply(request, origin, snapshot);
            if (mismatch)
            {
                response.Headers.Remove(ObservationHeaders.Request);
                response.Headers.Add(ObservationHeaders.Request, Guid.NewGuid().ToString("D"));
            }
            if (missingClock)
            {
                response.Headers.Clear();
            }
            browser.Advance(TimeSpan.FromMilliseconds(delay));
            return response;
        }
        using ClientHttpHandler handler = new((request, _) => Task.FromResult(Read(request)));

        using HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost/") };
        ManagementApi api = new(client, new(browser));
        DashboardPeerSnapshot snapshot = Assert.IsType<DashboardPeerSnapshot>(await api.GetAsync<DashboardPeerSnapshot>("/client/dashboard"));
        Assert.Equal(fresh, snapshot.ConfirmationAge?.Elapsed <= TimeSpan.FromSeconds(15));
        browser.Advance(TimeSpan.FromTicks(1));
        Assert.False(snapshot.ConfirmationAge?.Elapsed <= TimeSpan.FromSeconds(15));
    }

    /// <summary>旧形式でも、実体の異なる応答や未来の確認を他の Host の日時で補いません。</summary>
    /// <returns>時計差と確認経過時間を独立に判定した一覧です。</returns>
    [Fact]
    public async Task PeerListUsesTheRespondingHostsTimeAsync()
    {
        ObservationClock browser = new(), remote = new();
        remote.Adjust(TimeSpan.FromHours(1));
        ClientResponseClock discovery = new(browser), batch = new(remote);
        DiscoveredCluster cluster = Cluster(1, browser);
        HttpResponseMessage Read(HttpRequestMessage request)
        {
            string path = "/client/clusters";
            if (string.Equals(request.RequestUri!.AbsolutePath, path, StringComparison.Ordinal))
            {
                return Reply(request, discovery, new[] { cluster });
            }
            DateTimeOffset now = remote.GetUtcNow();
            DashboardPeerSnapshot[] rows =
            [
                Snapshot(cluster.ClusterId, cluster.Peers[0], now.AddSeconds(-3)),
                Snapshot(cluster.ClusterId, cluster.Peers[1], now.AddSeconds(-16)),
                Snapshot(cluster.ClusterId, cluster.Peers[2], now.AddMilliseconds(1)),
                Snapshot(cluster.ClusterId, cluster.Peers[3] with { InstanceId = Guid.NewGuid() }, now),
            ];
            return Reply(request, batch, rows);
        }
        using ClientHttpHandler handler = new((request, _) => Task.FromResult(Read(request)));
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost/") };
        PeerListTelemetry list = new(new(client, new(browser)));
        await list.RefreshAsync();
        Assert.Equal(4, list.Rows.Count);
        Assert.Equal("0", Assert.Single(list.Rows, row => row.Health is not null).Peer.PeerId);
    }

    /// <summary>各バッチに同じ数の Peer を配置し、発見情報の有効期間は稼働確認と別に測ります。</summary>
    /// <returns>一つの Cluster の発見応答です。</returns>
    private static DiscoveredCluster Cluster(int index, ObservationClock clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        PeerInfo[] peers = Enumerable.Range(0, 4).Select(id => new PeerInfo(id.ToString(System.Globalization.CultureInfo.InvariantCulture), Guid.NewGuid(),
            "host", "127.0.0.1", 1234, EPeerStatus.Ready, 0, now, now) { ObservationAge = new ObservationAge(clock) }).ToArray();
        if (index == 0)
        {
            peers = peers.Select(peer => peer with { ObservationAge = null }).ToArray();
        }
        return new(index.ToString(System.Globalization.CultureInfo.InvariantCulture), peers, [peers[0].PeerId], now);
    }

    /// <summary>一つの Host が同時に確認した稼働状態と計測値です。</summary>
    /// <returns>旧形式の日時だけを持つ観測データです。</returns>
    private static DashboardPeerSnapshot Snapshot(string cluster, PeerInfo peer, DateTimeOffset time) => new(cluster, peer, time, null,
        JsonSerializer.SerializeToElement(new PeerHealth(cluster, peer.PeerId, peer.InstanceId, EPeerStatus.Ready, null), ContractJson.Options),
        [new ResourceSample(Guid.NewGuid(), peer.PeerId, time, [], true, peer.InstanceId)]);

    /// <summary>実際の ClientHost と同じ照合 ID・連番・観測日時を付けます。</summary>
    /// <returns>一つの要求に対応する HTTP 応答です。</returns>
    private static HttpResponseMessage Reply(HttpRequestMessage request, ClientResponseClock clock, object body)
    {
        DefaultHttpContext context = new();
        context.Request.Headers[ObservationHeaders.Request] = Assert.Single(request.Headers.GetValues(ObservationHeaders.Request));
        clock.Write(context);
        JsonSerializerOptions options = new(ContractJson.Options);
        options.Converters.Add(new PeerObservationJsonConverter());
        HttpResponseMessage response = new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: options) };
        foreach ((string key, Microsoft.Extensions.Primitives.StringValues values) in context.Response.Headers)
        {
            response.Headers.TryAddWithoutValidation(key, values.ToArray());
        }
        return response;
    }
}
