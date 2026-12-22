using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence.History;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実 Core の再参加後、復旧基準点を保存しても遠隔ノードの完了記録が有効なことを確認します。</summary>
public sealed class CheckpointReceiptProcessTests
{
    /// <summary>受信側を再起動し、基準点の保存後に同じ配信 ID の要求をもう一度照会します。</summary>
    /// <returns>UDP の実送信、管理画面と同じ状態照会、未保存件数と容量の解放を確認します。</returns>
    [Fact]
    public async Task RejoinedCoreKeepsRemoteReceiptWithoutSendingTwiceAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, "host-a", 100);
        CorePeer second = new(cluster, "b", port, false, "host-b", 90);
        await using ConfiguredAsyncDisposable left = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = second.ConfigureAwait(true);
        await first.StartAsync();
        await second.StartAsync();
        Guid original = await JoinedAsync(first, second);
        await second.StopAsync();
        HashSet<string> previous = await RequireCheckpointAsync(second);
        await second.StartAsync();
        Guid instance = await JoinedAsync(first, second);
        Assert.NotEqual(original, instance);
        using UdpClient sink = new(new IPEndPoint(IPAddress.Loopback, 0));
        JsonElement settings = JsonSerializer.SerializeToElement(new
        {
            interfaceId = second.InterfaceId, localAddress = "127.0.0.1", remoteAddress = "127.0.0.1", remotePort = ((IPEndPoint)sink.Client.LocalEndPoint!).Port,
        });

        RemoteExecutionRequest Send(string text) => new(OperationIdentity.CreateExecution(), Guid.NewGuid(), "checkpoint", "test",
            new("send", "udp.send", settings, Target: new(EExecutionScope.One, ["b"])), new Dictionary<string, NodeValue>(StringComparer.Ordinal) { ["value"] = NodeValue.FromObject(text) },
            "b", instance, DateTimeOffset.UtcNow.AddMinutes(1), BufferedReceipt: true, ReceiptId: Guid.CreateVersion7());

        RemoteExecutionRequest request = Send("first");
        NodeResult result = await first.PostAsync<NodeResult>("nodes.execute", request);
        Assert.True(result.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(result));
        await AssertNextAsync(sink, "first");
        await CorePeer.WaitAsync(async token =>
        {
            HistoryCheckpointInfo[] checkpoints = await second.GetAsync<HistoryCheckpointInfo[]>("history.checkpoints", token).ConfigureAwait(false);
            return checkpoints.Any(item => !previous.Contains(item.Id)) && await DrainedAsync(second, token).ConfigureAwait(false);
        });

        // 再送でも元の成功を返し、UDP は送信しません。無通信を一定時間待つのではなく、
        // 別の要求で送った次のパケットを受信して、同じ出力が先に届いていないことを確認します。
        NodeResult replay = await first.PostAsync<NodeResult>("nodes.execute", request);
        Assert.Equal(ContractJson.Hash(result), ContractJson.Hash(replay));
        Assert.Equal(EOutcome.Succeeded, (await first.PostAsync<NodeResult>("nodes.execute", Send("next"))).Outcome);
        await AssertNextAsync(sink, "next");
        await CorePeer.WaitAsync(token => DrainedAsync(second, token));
        JsonElement stats = (await second.GetAsync<JsonElement>("status")).GetProperty("runtimeReceipts");
        Assert.InRange(stats.GetProperty("peakPending").GetInt32(), 1, 512);
        Assert.Equal(0, stats.GetProperty("slotLimitRejections").GetInt64());
        Assert.Equal(0, stats.GetProperty("knownRequestLimitRejections").GetInt64());
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("problem").ValueKind);
    }

    /// <summary>停止中の試験専用 DB に保持境界付きの変更を取り込みます。</summary>
    /// <returns>再起動後に新しい基準点が作成されたことを確認するための既存 ID です。</returns>
    private static async Task<HashSet<string>> RequireCheckpointAsync(CorePeer peer)
    {
        IDurableRepository store = await HistoryRetentionFixture.OpenAsync(peer, "b").ConfigureAwait(false);
        using HistoryArchiveService archive = new(store);
        SqliteRepository incoming = new(Path.Combine(peer.DirectoryPath, "incoming.db"));
        Assert.Equal(EOutcome.Succeeded, (await incoming.ApplyBatchAsync(Guid.NewGuid(), [new("workflow:checkpoint", "value", null, NodeValue.FromObject(1))]).ConfigureAwait(false)).Outcome);
        RepositorySnapshot snapshot = await incoming.ExportAsync().ConfigureAwait(false);
        HistoryRetentionBoundary boundary = new(new Dictionary<ERetentionCategory, DateTimeOffset>(), new Dictionary<ERetentionCategory, DateTimeOffset>(), default, DateTimeOffset.UtcNow, RetirementFormat: 1);
        Assert.True(await store.ImportAsync(snapshot with { HistoryBoundary = boundary }).ConfigureAwait(false));
        return (await archive.ReadCheckpointsAsync().ConfigureAwait(false)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>再起動前の通知ではなく、実際の配信先と送信側が認識している実体を照合します。</summary>
    /// <returns>遠隔実行先の現在の起動 ID です。</returns>
    private static async Task<Guid> JoinedAsync(CorePeer first, CorePeer second)
    {
        Guid instance = Guid.Empty;
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement target = await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            instance = target.GetProperty("instanceId").GetGuid();
            PeerInfo[] peers = (await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
            return target.GetProperty("status").GetString() is "ready" && peers.Any(peer => peer.InstanceId == instance && peer.Status == EPeerStatus.Ready);
        }).ConfigureAwait(false);

        return instance;
    }

    /// <summary>応答の到着と非同期保存の完了を区別します。</summary>
    /// <returns>開始済みの処理、未保存の記録と結果本文が残っていなければ true です。</returns>
    private static async Task<bool> DrainedAsync(CorePeer peer, CancellationToken cancellationToken = default)
    {
        JsonElement stats = (await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false)).GetProperty("runtimeReceipts");
        return stats.GetProperty("running").GetInt32() == 0 && stats.GetProperty("pending").GetInt32() == 0 && stats.GetProperty("retainedBytes").GetInt64() == 0;
    }

    /// <summary>受信したデータグラムを順番に一件ずつ確認します。</summary>
    /// <returns>最初に到着したメッセージの照合結果です。</returns>
    private static async Task AssertNextAsync(UdpClient sink, string expected)
    {
        await CorePeer.WaitAsync(_ => Task.FromResult(0 < sink.Available)).ConfigureAwait(false);
        Assert.Equal(expected, Encoding.UTF8.GetString((await sink.ReceiveAsync().ConfigureAwait(false)).Buffer));
    }
}
