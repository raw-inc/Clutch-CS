using System.Net.Http.Json;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Fleet;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実ClientHostから二クラスタ・二hostのCoreを既存Updaterで更新します。</summary>
public sealed class FleetUpdateProcessTests
{
    /// <summary>別プロセスが同じ ID の進捗を置換中でも、HTTP では完全な一版だけを返します。</summary>
    /// <returns>更新を実際に開始せず、進捗の保存とポーリングだけを重ねます。</returns>
    [Fact]
    public Task LookupDuringPublicationKeepsTheAcceptedOperationAsync() => UpdateTestWorkspace.RunAsync(async root =>
    {
        ClientHostProcess client = new(root);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = client.ConfigureAwait(true);
        await client.StartAsync().ConfigureAwait(true);
        Guid id = Guid.NewGuid();
        string path = Path.Combine(root, "fleet-updates", id.ToString("N") + ".json");
        string url = "client/updates/" + id.ToString("D");
        ReleaseManifest release = new("sample", "win-x64", "sample.exe", [], []);
        FleetUpdateRequest request = new(id, new(release, root), []);
        FleetUpdateStatus first = new(request, false, EOutcome.Unknown, [], DateTimeOffset.UtcNow);
        FleetUpdateStatus last = first with { Completed = true, Outcome = EOutcome.Succeeded };
        await UpdateProgressFile.WriteAsync(path, first).ConfigureAwait(true);
        await CheckAsync(false).ConfigureAwait(true);
        for (int pass = 0; pass < 64; pass++)
        {
            await Task.WhenAll(UpdateProgressFile.WriteAsync(path, first with { UpdatedAt = DateTimeOffset.UtcNow }), CheckAsync(false)).ConfigureAwait(true);
        }
        await UpdateProgressFile.WriteAsync(path, last).ConfigureAwait(true);
        await CheckAsync(true).ConfigureAwait(true);

        async Task CheckAsync(bool completed)
        {
            using HttpResponseMessage response = await client.SendAsync(HttpMethod.Get, url).ConfigureAwait(true);
            FleetUpdateStatus observed = await ReadProgressAsync(response, id).ConfigureAwait(true);
            Assert.Equal(completed, observed.Completed);
            Assert.Equal(completed ? EOutcome.Succeeded
                                   : EOutcome.Unknown, observed.Outcome);
        }
    });

    /// <summary>HTTP 成功でも本文が null なら、操作 ID と応答コードを残してその場で失敗させます。</summary>
    /// <returns>照会した操作と一致する進捗です。</returns>
    private static async Task<FleetUpdateStatus> ReadProgressAsync(HttpResponseMessage response, Guid id, CancellationToken cancellationToken = default)
    {
        string context = $"operation={id:D}; http={(int)response.StatusCode}";
        if (!response.IsSuccessStatusCode)
        {
            Assert.Fail(context + "; " + await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        FleetUpdateStatus? status = await response.Content.ReadFromJsonAsync<FleetUpdateStatus>(ClientObservationJson.Options, cancellationToken).ConfigureAwait(false);
        Assert.True(status is not null, context + "; result=null");
        Assert.Equal(id, status.Request.OperationId);
        return status;
    }

    /// <summary>画面APIの固定計画・受付・継続・再読込みから四ピアの新実体確認まで通します。</summary>
    /// <returns>本番とは独立した実UDP・HTTP・プロセス入替の検証です。</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task ClientHostUpdatesEveryPeerAcrossClustersAndRetainsTheResults(int parallelism)
        => UpdateTestWorkspace.RunAsync(root => VerifyFleetAsync(root, parallelism));

    /// <summary>複数クラスターの更新完了と履歴の再読込みを確認します。</summary>
    /// <returns>試験用プロセスと通信の終了までを含む検証です。</returns>
    private static async Task VerifyFleetAsync(string root, int parallelism)
    {
        string payload = Path.Combine(root, "release");
        ReleaseManifest old = await RollingUpdatePeer.PackageAsync(payload).ConfigureAwait(true);
        ReleaseManifest release = old with { ReleaseId = "new" };
        List<RollingUpdatePeer> peers = [];
        Dictionary<(string Cluster, string Peer), Guid> original = [];
        ClientHostProcess client = new(Path.Combine(root, "client"));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable clientLifetime = ((IAsyncDisposable)client).ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        try
        {
            for (int index = 0; index < 2; index++)
            {
                string cluster = Guid.NewGuid().ToString("N");
                int port = CorePeer.AvailablePort();
                foreach (string host in new[] { "host-a", "host-b" })
                {
                    string first = "host-a";
                    RollingUpdatePeer peer = new(root, cluster, host, port, payload, old, string.Equals(host, first, StringComparison.Ordinal));
                    peers.Add(peer);
                    original[(cluster, host)] = await peer.StartAsync(timeout.Token).ConfigureAwait(true);
                }
            }
            await client.StartAsync(timeout.Token).ConfigureAwait(true);
            using (HttpResponseMessage configured = await client.SendAsync(HttpMethod.Put, "client/networks",
                peers.Select(peer => peer.Binding).Distinct().ToArray(), cancellationToken: timeout.Token).ConfigureAwait(true))
            {
                configured.EnsureSuccessStatusCode();
            }
            FleetUpdateRequest? plan = null;
            FleetReleaseSelection selection = new(release, payload, true, PeerTimeoutMilliseconds: 60000, MaximumParallelism: parallelism);
            await CorePeer.WaitAsync(async token =>
            {
                using HttpResponseMessage preview = await client.SendAsync(HttpMethod.Post, "client/updates/preview", selection, cancellationToken: token).ConfigureAwait(true);
                if (!preview.IsSuccessStatusCode)
                {
                    return false;
                }
                plan = await preview.Content.ReadFromJsonAsync<FleetUpdateRequest>(ClientObservationJson.Options, token).ConfigureAwait(true);
                return plan?.Targets.Count == 4;
            }, timeout.Token).ConfigureAwait(true);
            Assert.Equal(parallelism, plan!.Release.MaximumParallelism);
            Assert.Equal(2, plan.Targets.Select(target => target.Peer.HostId).Distinct().Count());
            using (HttpResponseMessage accepted = await client.SendAsync(HttpMethod.Post, "client/updates", plan, cancellationToken: timeout.Token).ConfigureAwait(true))
            {
                accepted.EnsureSuccessStatusCode();
            }
            using (HttpResponseMessage duplicate = await client.SendAsync(HttpMethod.Post, "client/updates", plan, cancellationToken: timeout.Token).ConfigureAwait(true))
            {
                await ReadProgressAsync(duplicate, plan.OperationId, timeout.Token).ConfigureAwait(true);
            }
            FleetUpdateStatus status;

            // 最大並列数までの利用はFleetUpdateParallelTestsで処理を保持して確認します。
            // ここでは照会の間に更新が完了しても、実際の入替と排他条件を検証できます。
            do
            {
                using HttpResponseMessage response = await client.SendAsync(HttpMethod.Get, "client/updates/" + plan.OperationId.ToString("D"), cancellationToken: timeout.Token).ConfigureAwait(true);
                status = await ReadProgressAsync(response, plan.OperationId, timeout.Token).ConfigureAwait(true);
                FleetUpdatePeerProgress[] active = status.Peers.Where(peer => peer.State is "Preparing" or "Updating" or "Retrying").ToArray();
                Assert.InRange(active.Length, 0, plan.Release.MaximumParallelism);
                Assert.Equal(active.Length, active.Select(peer => peer.Target.ClusterId).Distinct().Count());
                Assert.Equal(active.Length, active.Select(peer => peer.Target.Peer.HostId).Distinct().Count());
                if (!status.Completed)
                {
                    await Task.Delay(500, timeout.Token).ConfigureAwait(true);
                }
            }
            while (!status.Completed);
            Assert.True(status.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(status, ContractJson.Options));
            Assert.All(status.Peers, peer => Assert.Equal("Completed", peer.State));
            Assert.All(status.Peers, peer => Assert.Single(peer.Attempts));
            using (HttpResponseMessage overview = await client.SendAsync(HttpMethod.Get, "client/updates", cancellationToken: timeout.Token).ConfigureAwait(true))
            {
                FleetUpdateView[] views = (await overview.Content.ReadFromJsonAsync<FleetUpdateView[]>(ClientObservationJson.Options, timeout.Token).ConfigureAwait(true))!;
                Assert.Equal(plan.OperationId, Assert.Single(views).OperationId);
                Assert.Equal(4, views[0].Peers.Count);
                Assert.Equal(EOutcome.Succeeded, views[0].Outcome);
            }
            foreach (RollingUpdatePeer peer in peers)
            {
                JsonElement health = await peer.HealthAsync(timeout.Token).ConfigureAwait(true);
                Assert.True(health.GetProperty("ready").GetBoolean());
                Assert.NotEqual(original[(peer.Cluster, peer.Peer)], health.GetProperty("instanceId").GetGuid());
                Assert.Equal(JsonValueKind.Null, health.GetProperty("maintenance").ValueKind);
            }
            await client.StopAsync(timeout.Token).ConfigureAwait(true);
            await client.StartAsync(timeout.Token).ConfigureAwait(true);
            using HttpResponseMessage reloaded = await client.SendAsync(HttpMethod.Get, "client/updates/" + plan.OperationId.ToString("D"), cancellationToken: timeout.Token).ConfigureAwait(true);
            FleetUpdateStatus restored = await ReadProgressAsync(reloaded, plan.OperationId, timeout.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, restored.Outcome);
            Assert.Equal(status.Peers.SelectMany(peer => peer.Attempts).Select(attempt => attempt.OperationId),
                restored.Peers.SelectMany(peer => peer.Attempts).Select(attempt => attempt.OperationId));
        }
        finally
        {
            // どれか一台の停止に失敗しても、ほかの試験用 Core はすべて終了させます。
            await Task.WhenAll(peers.Select(static peer => peer.DisposeAsync().AsTask())).ConfigureAwait(true);
        }
    }
}
