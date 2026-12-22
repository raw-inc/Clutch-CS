using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.History;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>担当を引き継いだ Peer と、引き継ぎ前の DB を持つ Peer が実通信で再合流する場合を検証します。</summary>
public sealed class ListenerAssignmentRejoinTests
{
    private static readonly string[] hosts = ["host-a", "host-b"];
    private const string Workflow = "rejoining-listeners";
    private const string Receiver = "receive";
    private const string All = "all-clocks";
    private const string Direct = "direct-clock";

    /// <summary>元の Coordinator を戻す前に引継ぎ先も停止する場合と、稼働したまま戻す場合を比較します。</summary>
    /// <returns>担当版と実体の一致、無関係な待ち受けの継続、一回の受信に対する処理件数です。</returns>
    [Theory]
    [InlineData(false, "osc.udp.receive")]
    [InlineData(true, "udp.receive")]
    public async Task OnlyTheCurrentOwnerProcessesTheDatagramAsync(bool restartSurvivor, string type)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, "host-a", 100);
        CorePeer second = new(cluster, "b", port, false, "host-b", 90);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync();
        await second.StartAsync();
        await JoinedAsync(first, second);
        await SaveAsync(first, type);
        await AssignedAsync(first, second);
        IDurableRepository origin = await HistoryRetentionFixture.OpenAsync(first, "a");
        IDurableRepository receiver = await HistoryRetentionFixture.OpenAsync(second, "b");
        SourcePcAssignment original = await ReadAsync(origin, Receiver);
        await HistoryRetentionFixture.WaitForSettlementAsync(origin, receiver, original.OperationId);
        Guid direct = Listening(await second.GetAsync<JsonElement>("status"), Direct).Single().GetProperty("id").GetGuid();

        await first.StopAsync();
        await AloneAsync(second, "b");
        SourcePcAssignment during = await ReadAsync(receiver, Receiver);
        Assert.NotEqual(original.OperationId, during.OperationId);
        Assert.Equal("b", Assert.Single(during.Targets).PeerId);
        Assert.Equal(Assert.Single(during.ConfirmedPeers).InstanceId, Assert.Single(during.Targets).InstanceId);
        Assert.Equal(direct, Listening(await second.GetAsync<JsonElement>("status"), Direct).Single().GetProperty("id").GetGuid());
        if (restartSurvivor)
        {
            await second.StopAsync();
            await first.StartAsync();
            await AloneAsync(first, "a");
            await second.StartAsync();
        }
        else
        {
            await first.StartAsync();
        }
        await JoinedAsync(first, second);
        await AssignedAsync(first, second);
        JsonElement a = await first.GetAsync<JsonElement>("status");
        JsonElement b = await second.GetAsync<JsonElement>("status");
        if (!restartSurvivor)
        {
            Assert.Equal(direct, Listening(b, Direct).Single().GetProperty("id").GetGuid());
        }
        PeerInfo[] peers = a.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        foreach (string node in new[] { Receiver, All })
        {
            SourcePcAssignment assignment = await ReadAsync(origin, node);
            Assert.Equal(ContractJson.Hash(assignment), ContractJson.Hash(await ReadAsync(receiver, node)));
            Assert.Equal(peers.Select(Identity).Order(), assignment.ConfirmedPeers.Select(Identity).Order());
            Assert.All(assignment.Targets, target => Assert.Contains(Identity(target), peers.Select(Identity)));
            if (string.Equals(node, Receiver, StringComparison.Ordinal))
            {
                Assert.Equal("a", Assert.Single(assignment.Targets).PeerId);
                Assert.NotEqual(during.OperationId, assignment.OperationId);
            }
            else
            {
                Assert.Equal(peers.Select(Identity).Order(), assignment.Targets.Select(Identity).Order());
            }
        }

        // 各実体に OS が別々のポートを割り当てるため、同じポートを開けないことを一台制御の成功と誤認しません。
        JsonElement listener = Assert.Single(Listening(a, Receiver).Concat(Listening(b, Receiver)));
        IPEndPoint endpoint = IPEndPoint.Parse(listener.GetProperty("status").GetProperty("message").GetString()!);
        using UdpClient sender = new(new IPEndPoint(IPAddress.Loopback, 0));
        await sender.SendAsync(Encoding.ASCII.GetBytes("/cue\0\0\0\0,\0\0\0"), endpoint);
        await CorePeer.WaitAsync(async token => (await ReceivedAsync(first, token).ConfigureAwait(false)).Length != 0);
        await AssignedAsync(first, second);
        TargetNodeResult received = Assert.Single((await ReceivedAsync(first)).Concat(await ReceivedAsync(second)));
        Assert.Equal("a", received.PeerId);
        Assert.Equal(EOutcome.Succeeded, received.Result.Outcome);
    }

    /// <summary>一台で受信するノードと、全台と個別指定のタイマーを同じ WF に登録します。</summary>
    /// <returns>保存して有効化したワークフローの確認です。</returns>
    private static async Task SaveAsync(CorePeer peer, string type)
    {
        JsonElement future = JsonSerializer.SerializeToElement(new { mode = "once", at = "2099-01-01T00:00:00Z" });
        WorkflowDefinition definition = new(Workflow, "Listener rejoin", [
            new("pc", PcSelectionPorts.SelectNode, JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = hosts })),
            new(Receiver, type, JsonSerializer.SerializeToElement(new { interfaceId = peer.InterfaceId, localAddress = "127.0.0.1", localPort = 0 }), StartOnLoad: true),
            new(All, "scheduling.timer", future, StartOnLoad: true, PcExecution: EPcExecutionMode.All),
            new(Direct, "scheduling.timer", future, Target: new(EExecutionScope.One, ["b"]), StartOnLoad: true),
        ], [new("pc", "value", Receiver, PcSelectionPorts.Execution), new("pc", "value", All, PcSelectionPorts.Execution)], Enabled: true);
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(false);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
    }

    /// <summary>再起動前の実体を一致とみなさない比較単位です。</summary>
    /// <returns>Peer と起動実体の組です。</returns>
    private static (string Peer, Guid Instance) Identity(PeerInfo peer) => (peer.PeerId, peer.InstanceId);

    /// <summary>両側で現在の二台と Coordinator が一致するまで待ちます。</summary>
    /// <returns>再参加が完了した状態です。</returns>
    private static Task JoinedAsync(CorePeer first, CorePeer second) => CorePeer.WaitAsync(async token =>
    {
        JsonElement a = await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        JsonElement b = await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        PeerInfo[] left = a.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        PeerInfo[] right = b.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        return a.GetProperty("coordinator").GetString() is "a" && b.GetProperty("coordinator").GetString() is "a"
            && left.Length == 2 && left.Concat(right).All(peer => peer.Status == EPeerStatus.Ready)
            && left.Select(Identity).Order().SequenceEqual(right.Select(Identity).Order());
    });

    /// <summary>離脱した側の担当を実際に引き継いでから次の停止へ進みます。</summary>
    /// <returns>単独運転での担当確定と受信開始です。</returns>
    private static Task AloneAsync(CorePeer peer, string id) => CorePeer.WaitAsync(async token =>
    {
        JsonElement state = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        return string.Equals(state.GetProperty("coordinator").GetString(), id, StringComparison.Ordinal)
            && Listening(state, Receiver).Count() == 1 && Listening(state, All).Count() == 1;
    });

    /// <summary>過去のセッションではなく、実際に待ち受けているノードを両側で確認します。</summary>
    /// <returns>一台指定は A だけ、全台指定は A と B、直接指定は B で受信できる状態です。</returns>
    private static Task AssignedAsync(CorePeer first, CorePeer second) => CorePeer.WaitAsync(async token =>
    {
        JsonElement a = await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        JsonElement b = await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        return Listening(a, Receiver).Count() == 1 && !Listening(b, Receiver).Any()
            && Listening(a, All).Count() == 1 && Listening(b, All).Count() == 1 && Listening(b, Direct).Count() == 1
            && a.GetProperty("automaticSourceProblems").GetArrayLength() == 0 && b.GetProperty("automaticSourceProblems").GetArrayLength() == 0;
    });

    /// <summary>待ち受け済みのセッションだけを取り出します。</summary>
    /// <returns>指定した入力の稼働中セッションです。</returns>
    private static IEnumerable<JsonElement> Listening(JsonElement state, string node) => state.GetProperty("sources").EnumerateArray().Where(item =>
        item.GetProperty("workflowId").GetString() is Workflow && string.Equals(item.GetProperty("nodeId").GetString(), node, StringComparison.Ordinal)
        && item.GetProperty("status").GetProperty("state").GetString() is "listening");

    /// <summary>複製された担当の本文を読み取ります。</summary>
    /// <returns>指定したノードの現在の担当です。</returns>
    private static async Task<SourcePcAssignment> ReadAsync(IDurableRepository store, string node)
    {
        DurableEntry entry = Assert.IsType<DurableEntry>(await store.ReadAsync(SourcePcAssignments.ScopePrefix + Workflow, node).ConfigureAwait(false));
        return entry.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
    }

    /// <summary>入力の完了通知とは区別し、パケットを処理した実行結果だけを数えます。</summary>
    /// <returns>対象ノードが受信値を出力した履歴です。</returns>
    private static async Task<TargetNodeResult[]> ReceivedAsync(CorePeer peer, CancellationToken cancellationToken = default)
    {
        ExecutionHistoryPage history = await peer.GetAsync<ExecutionHistoryPage>("executions.list", cancellationToken).ConfigureAwait(false);
        return history.Entries.Select(item => item.Report).OfType<ExecutionReport>().Where(report => report.WorkflowId is Workflow)
            .SelectMany(report => report.Nodes).Where(node => node.NodeId is Receiver).SelectMany(node => node.Targets)
            .Where(target => target.Result.Outputs.ContainsKey("value")).ToArray();
    }
}
