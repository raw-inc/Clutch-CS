using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>退役を一時離脱や停止と区別し、複数の実 Core と独立した保存先で復帰順を変えます。</summary>
public sealed class PeerRetirementTests
{
    private const string Retiring = "c";
    private const string Offline = "e";
    private static readonly string[] hosts = ["host-c"];

    /// <summary>別の参加者も不在のとき、通信できる側だけで確定し、後の参加で旧機を復活させません。</summary>
    /// <returns>誤操作の拒否、元結果の確認、代表交代、旧機と交換機、別クラスタへの影響の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetireOnlyTheConfirmedMembershipAsync(bool partition)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int[] ports = CorePeer.AvailableUdpPorts(2);
        int port = ports[0];
        CorePeer a = new(cluster, "a", port, true, "host-a", 100);
        CorePeer b = new(cluster, "b", port, false, "host-b", 90);
        CorePeer c = new(cluster, "c", port, false, "host-c");
        CorePeer d = new(cluster, "d", port, false, "host-d");
        CorePeer e = new(cluster, "e", port, false, "host-e");
        CorePeer other = new(Guid.NewGuid().ToString("N"), "c", ports[1], true, "host-c");
        await using ConfiguredAsyncDisposable lifetimeA = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeB = b.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeC = c.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeD = d.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable lifetimeE = e.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable otherLifetime = other.ConfigureAwait(true);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        await other.StartAsync();
        int count = 3;
        if (partition)
        {
            await e.StartAsync();
            count++;
        }
        await ReadyAsync(a, count);
        await ReadyAsync(b, count);
        PeerInfo online = (await PeersAsync(a)).Single(item => item.PeerId is Retiring);
        PeerRetirementTarget target = new(cluster, "c", "host-c", online.InstanceId);
        Assert.Null((await PreviewAsync(a, target)).Confirmation);
        await c.StopAsync();
        if (partition)
        {
            await e.StopAsync();
        }
        await AbsentAsync(a, b);
        PeerRetirementPreview before = await PreviewAsync(a, target);
        Assert.True(before.Confirmation is not null, JsonSerializer.Serialize(before));
        Assert.Null((await PreviewAsync(b, target)).Confirmation);
        Assert.Null((await PreviewAsync(a, target with { HostId = "host-b" })).Confirmation);
        Assert.Null((await PreviewAsync(a, target with { ClusterId = "other" })).Confirmation);
        WorkflowDefinition definition = new("disabled", "Not active", [
            new("pc", PcSelectionPorts.SelectNode, JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = hosts })),
            new("receiver", "udp.receive", JsonSerializer.SerializeToElement(new { interfaceId = a.InterfaceId, localAddress = "127.0.0.1", localPort = 0 }), StartOnLoad: true),
        ], [new("pc", "value", "receiver", PcSelectionPorts.Execution)], Enabled: false);
        WorkflowSaveResult saved = await a.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null));
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        PeerRetirementRequest stale = new(Guid.NewGuid(), target, before.Confirmation);
        Assert.Equal(EOutcome.NotExecuted, (await a.PostAsync<PeerRetirementResult>("cluster.retire", stale)).Outcome);
        PeerRetirementPreview preview = await PreviewAsync(a, target);
        Assert.Contains(preview.Impacts, entry => entry.Kind is "DisabledWorkflow" && entry.Key.EndsWith("/disabled/pc", StringComparison.Ordinal));
        Assert.Equal(["a", "b"], preview.Members);
        PeerRetirementRequest request = new(Guid.NewGuid(), target, Assert.IsType<string>(preview.Confirmation));
        PeerRetirementResult result = await a.PostAsync<PeerRetirementResult>("cluster.retire", request);
        Assert.True(result.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(result));
        Assert.Equal(result, await a.PostAsync<PeerRetirementResult>("cluster.retire", request));
        Assert.Equal(EOutcome.NotExecuted, (await a.PostAsync<PeerRetirementResult>("cluster.retire", request with { Target = target with { PeerId = "e" } })).Outcome);
        await ExcludedAsync(a, b);
        await a.StopAsync();
        await CorePeer.WaitAsync(async token => (await b.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("coordinator").GetString() is "b");
        Assert.Equal(result, await b.GetAsync<PeerRetirementResult>("cluster.retire.status", request.OperationId.ToString()));
        await b.StopAsync();
        await b.StartAsync();
        await a.StartAsync();
        await ExcludedAsync(a, b);
        if (partition)
        {
            await e.StartAsync();
            await ExcludedAsync(e, b);
        }

        // 退役した実体は通常の発見一覧に載らないため、起動判定には独立 DB に残る確認記録を使います。
        c.StartProcess();
        IDurableRepository old = await HistoryRetentionFixture.OpenAsync(c, "c");
        await CorePeer.WaitAsync(async token => await old.ReadAsync("peer:c:retired:" + cluster, request.OperationId.ToString("N"), token).ConfigureAwait(false) is not null);
        await d.StartAsync();
        await ReadyAsync(d, count);
        await ExcludedAsync(a, d);
        Assert.Equal("c", Assert.Single(await PeersAsync(other)).PeerId);
        Assert.True((await other.GetAsync<JsonElement>("health")).GetProperty("ready").GetBoolean());
        Assert.Empty((await d.GetAsync<JsonElement>("status")).GetProperty("sources").EnumerateArray());
        IDurableRepository incoming = await HistoryRetentionFixture.OpenAsync(d, "d");
        StoredWorkflow? unchanged = (await incoming.ReadAsync("workflows", definition.Id))?.Value?.Json.Deserialize<StoredWorkflow>();
        Assert.Equal(saved.Revision, unchanged?.Revision);
        Assert.False(unchanged?.Definition.Enabled);
    }

    /// <summary>管理照会を経由して現在の参加者を読みます。</summary>
    /// <returns>接続先が観測している一覧です。</returns>
    private static async Task<PeerInfo[]> PeersAsync(CorePeer peer, CancellationToken cancellationToken = default)
        => (await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false)).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;

    /// <summary>最後の実体を固定したプレビューを取得します。</summary>
    /// <returns>確定条件と設定への影響です。</returns>
    private static Task<PeerRetirementPreview> PreviewAsync(CorePeer peer, PeerRetirementTarget target)
        => peer.GetAsync<PeerRetirementPreview>("cluster.retire.preview", target);

    /// <summary>未参加を含めず、指定台数の参加を確認します。</summary>
    /// <returns>通常参加が完了した状態です。</returns>
    private static Task ReadyAsync(CorePeer peer, int count) => CorePeer.WaitAsync(async token =>
        (await PeersAsync(peer, token).ConfigureAwait(false)).Count(item => item.Status == EPeerStatus.Ready) == count);

    /// <summary>一時停止だけでは既知の Peer が消えないことも確認します。</summary>
    /// <returns>稼働中の両端で対象を利用不能と観測した状態です。</returns>
    private static Task AbsentAsync(CorePeer a, CorePeer b) => CorePeer.WaitAsync(async token =>
    {
        foreach (CorePeer peer in new[] { a, b })
        {
            PeerInfo[] known = await PeersAsync(peer, token).ConfigureAwait(false);
            if (!known.Any(item => item.PeerId is Retiring && item.Status == EPeerStatus.Unavailable)
                || known.Any(item => item.PeerId is Offline && item.Status != EPeerStatus.Unavailable))
            {
                return false;
            }
        }
        return true;
    });

    /// <summary>不在のまま維持された場合と、正式に退役した場合を区別します。</summary>
    /// <returns>両方の Core が通常参加し、旧機が一覧から外れた状態です。</returns>
    private static Task ExcludedAsync(CorePeer a, CorePeer b) => CorePeer.WaitAsync(async token =>
    {
        foreach (CorePeer peer in new[] { a, b })
        {
            PeerInfo[] known = await PeersAsync(peer, token).ConfigureAwait(false);
            if (known.Any(item => item.PeerId is Retiring) || known.Count(item => item.Status == EPeerStatus.Ready) < 2)
            {
                return false;
            }
        }
        return true;
    });
}
