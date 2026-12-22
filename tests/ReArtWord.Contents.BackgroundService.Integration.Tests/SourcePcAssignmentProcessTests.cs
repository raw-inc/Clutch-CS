using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Preview;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using Xunit;
using Xunit.Abstractions;
using static ReArtWord.Contents.BackgroundService.Integration.Tests.HistoryRetentionFixture;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>履歴保守をまたぐ自動待受を実CoreとループバックのOSC入力で確認します。</summary>
public sealed class SourcePcAssignmentProcessTests(ITestOutputHelper output)
{
    private const string Workflow = "source-retention";
    private const string Selected = "selected";
    private const string Direct = "direct";

    /// <summary>保守後もPC選択経由と直接指定の両方で入力を受け取り、再起動後は新しい実体が待ち受けます。</summary>
    /// <returns>実際の受信と、旧担当の設定を変えずに起動した結果です。</returns>
    [Fact]
    public async Task SelectedAndDirectListenersSurviveExpirationAndRestartAsync()
    {
        int[] ports = CorePeer.AvailableUdpPorts(3);
        CorePeer peer = new(Guid.NewGuid().ToString("N"), "a", ports[0], true, "host-a");
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        output.WriteLine(peer.DirectoryPath);
        IDurableRepository store = await OpenAsync(peer, "a").ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        await SaveAsync(peer, ports, "a").ConfigureAwait(true);
        (Guid Selected, Guid Direct) sessions = await WaitForListenersAsync(peer).ConfigureAwait(true);
        SourcePcAssignment original = await ReadAsync(store).ConfigureAwait(true);
        await MaintainAsync(store).ConfigureAwait(true);
        Assert.Equal(sessions, await WaitForListenersAsync(peer).ConfigureAwait(true));
        await ReceiveAsync(peer, ports).ConfigureAwait(true);
        Assert.Equal(original.OperationId, (await ReadAsync(store).ConfigureAwait(true)).OperationId);
        Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(original.OperationId).ConfigureAwait(true))?.Outcome);
        await peer.StopAsync().ConfigureAwait(true);
        JsonElement health = await peer.StartAsync().ConfigureAwait(true);
        await WaitForListenersAsync(peer).ConfigureAwait(true);
        SourcePcAssignment current = await ReadAsync(store).ConfigureAwait(true);
        Assert.Equal(original.ChoiceRevision, current.ChoiceRevision);
        Assert.NotEqual(original.OperationId, current.OperationId);
        Assert.Equal(health.GetProperty("instanceId").GetGuid(), Assert.Single(current.Targets).InstanceId);
        await ReceiveAsync(peer, ports).ConfigureAwait(true);
    }

    /// <summary>担当の確定結果だけが欠けた場合、停止履歴の有無にかかわらず対象ノードを特定できます。</summary>
    /// <returns>管理状態とログ、独立した受信の継続、担当復旧後の実通信の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingConfirmationIsReportedUntilListeningResumesAsync(bool restart)
    {
        int[] ports = CorePeer.AvailableUdpPorts(3);
        CorePeer peer = new(Guid.NewGuid().ToString("N"), "a", ports[0], true, "host-a");
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        output.WriteLine(peer.DirectoryPath);
        IDurableRepository store = await OpenAsync(peer, "a").ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        await SaveAsync(peer, ports, "a").ConfigureAwait(true);
        (Guid Selected, Guid Direct) original = await WaitForListenersAsync(peer).ConfigureAwait(true);
        if (restart)
        {
            await peer.StopAsync().ConfigureAwait(true);
        }

        // 担当の本文は保存し、本文から参照する操作だけを未確定にします。
        string scope = SourcePcAssignments.ScopePrefix + Workflow;
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(scope, Selected).ConfigureAwait(true));
        SourcePcAssignment assignment = (await ReadAsync(store).ConfigureAwait(true)) with { OperationId = Guid.NewGuid() };
        DurableReceipt pending = await store.ApplyBatchAsync(Guid.NewGuid(), [new(scope, Selected, current.Version, NodeValue.FromObject(assignment))]).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, pending.Outcome);
        if (restart)
        {
            await peer.StartAsync().ConfigureAwait(true);
        }
        JsonElement status = default;
        await CorePeer.WaitAsync(async token =>
        {
            status = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            return status.GetProperty("automaticSourceProblems").GetArrayLength() == 1 &&
                Listening(status) is [var active] && active.GetProperty("nodeId").GetString() is Direct;
        }).ConfigureAwait(true);
        Assert.Equal("ready", status.GetProperty("status").GetString());
        Assert.Empty(status.GetProperty("sourceFailures").EnumerateObject());
        JsonElement[] previous = status.GetProperty("sources").EnumerateArray().Where(source => source.GetProperty("nodeId").GetString() is Selected).ToArray();
        if (restart)
        {
            Assert.Empty(previous);
        }
        else
        {
            Assert.Equal("completed", Assert.Single(previous).GetProperty("status").GetProperty("state").GetString());
            Assert.Equal(original.Direct, Assert.Single(Listening(status)).GetProperty("id").GetGuid());
        }
        JsonElement dashboard = await peer.GetAsync<JsonElement>("dashboard.current").ConfigureAwait(true);
        AutomaticSourceProblem problem = Assert.Single(dashboard.GetProperty("status").GetProperty("automaticSourceProblems").Deserialize<AutomaticSourceProblem[]>(ContractJson.Options)!);
        Assert.Equal(new AutomaticSourceProblem(Workflow, Selected, "source.assignmentUnconfirmed"), problem);

        DurableEntry saved = Assert.Single(pending.Entries);
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(assignment.OperationId, [new(scope, Selected, saved.Version, saved.Value)]).ConfigureAwait(true)).Outcome);
        (Guid Selected, Guid Direct) resumed = await WaitForListenersAsync(peer).ConfigureAwait(true);
        Assert.NotEqual(original.Selected, resumed.Selected);
        Assert.Equal(Assert.Single(Listening(status)).GetProperty("id").GetGuid(), resumed.Direct);
        await ReceiveAsync(peer, ports).ConfigureAwait(true);
        LogQuery query = new(WorkflowId: Workflow, NodeId: Selected);
        LogQueryResult? logs = null;
        await CorePeer.WaitAsync(async token =>
        {
            logs = await peer.GetAsync<LogQueryResult>("logs.query", query, token).ConfigureAwait(false);
            return logs.Entries.Any(entry => Reason(entry) is "source.listeningResumed");
        }).ConfigureAwait(true);
        Assert.Equal("WARN", Assert.Single(logs!.Entries, entry => Reason(entry) is "source.assignmentUnconfirmed").Level);
        Assert.Equal("INFO", Assert.Single(logs.Entries, entry => Reason(entry) is "source.listeningResumed").Level);
        Assert.Empty((await peer.GetAsync<JsonElement>("status").ConfigureAwait(true)).GetProperty("automaticSourceProblems").EnumerateArray());
    }

    /// <summary>同じノードの受信ログと、担当の状態遷移を区別します。</summary>
    /// <returns>診断の理由コードです。</returns>
    private static string? Reason(WorkflowLogEntry entry)
    {
        const string reason = "reasonCode";
        if (entry.Data?.Json is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(reason, out JsonElement code))
        {
            return code.GetString();
        }
        return null;
    }

    /// <summary>受信側がCoordinatorを引き継いでも待受を作り直さず、両Peerの再起動後は新しい実体だけを選びます。</summary>
    /// <returns>複製先の操作結果・担当の一意性・両経路での受信確認です。</returns>
    [Fact]
    public async Task ReceiverKeepsListeningThroughCoordinatorChangeAndJointRestartAsync()
    {
        int[] ports = CorePeer.AvailableUdpPorts(3);
        string cluster = Guid.NewGuid().ToString("N");
        CorePeer first = new(cluster, "a", ports[0], true, "host-a", 100);
        CorePeer second = new(cluster, "b", ports[0], false, "host-b", 90);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        output.WriteLine(first.DirectoryPath);
        IDurableRepository origin = await OpenAsync(first, "a").ConfigureAwait(true);
        IDurableRepository receiver = await OpenAsync(second, "b").ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        await WaitForClusterAsync(first, second, "a").ConfigureAwait(true);
        await SaveAsync(first, ports, "b").ConfigureAwait(true);
        (Guid Selected, Guid Direct) sessions = await WaitForListenersAsync(second).ConfigureAwait(true);
        SourcePcAssignment original = await ReadAsync(origin).ConfigureAwait(true);
        Assert.Equal(2, original.ConfirmedPeers.Count);
        await WaitForSettlementAsync(origin, receiver, original.OperationId).ConfigureAwait(true);
        await Task.WhenAll(MaintainAsync(origin), MaintainAsync(receiver)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await receiver.ReadReceiptAsync(original.OperationId).ConfigureAwait(true))?.Outcome);
        await first.StopAsync().ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
            (await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("coordinator").GetString() is "b").ConfigureAwait(true);
        Assert.Equal(sessions, await WaitForListenersAsync(second).ConfigureAwait(true));
        Assert.Equal(original.OperationId, (await ReadAsync(receiver).ConfigureAwait(true)).OperationId);
        await ReceiveAsync(second, ports).ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await WaitForClusterAsync(first, second, "a").ConfigureAwait(true);
        await Task.WhenAll(first.StopAsync(), second.StopAsync()).ConfigureAwait(true);
        await RestoreExpiredAssignmentAsync(origin, receiver, original).ConfigureAwait(true);
        JsonElement[] resumed = await Task.WhenAll(first.StartAsync(), second.StartAsync()).ConfigureAwait(true);
        await WaitForClusterAsync(first, second, "a").ConfigureAwait(true);
        await WaitForListenersAsync(second).ConfigureAwait(true);
        Assert.Empty(Listening(await first.GetAsync<JsonElement>("status").ConfigureAwait(true)));

        // 受信側の開始と各 Peer の診断の更新は別々の巡回で行われます。
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement[] states = await Task.WhenAll(first.GetAsync<JsonElement>("status", token), second.GetAsync<JsonElement>("status", token)).ConfigureAwait(false);
            return states.All(state => state.GetProperty("automaticSourceProblems").GetArrayLength() == 0);
        }).ConfigureAwait(true);
        SourcePcAssignment replacement = await ReadAsync(receiver).ConfigureAwait(true);
        Assert.Equal(replacement.OperationId, (await ReadAsync(origin).ConfigureAwait(true)).OperationId);
        Assert.NotEqual(original.OperationId, replacement.OperationId);
        Assert.Equal(resumed[1].GetProperty("instanceId").GetGuid(), Assert.Single(replacement.Targets).InstanceId);
        await ReceiveAsync(second, ports).ConfigureAwait(true);
    }

    /// <summary>担当の競合を基準点に記録した Peer が戻ったとき、無関係な待受を止めずに担当を決め直します。</summary>
    /// <returns>両方の版を親に持つ新しい担当、実際の待受先と OSC 入力の確認です。</returns>
    [Fact]
    public async Task RejoiningCoordinatorResolvesBothCheckpointedAssignmentsAsync()
    {
        int[] ports = CorePeer.AvailableUdpPorts(3);
        string cluster = Guid.NewGuid().ToString("N");
        CorePeer first = new(cluster, "a", ports[0], true, "host-a", 100);
        CorePeer second = new(cluster, "b", ports[0], false, "host-b", 90);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        output.WriteLine(first.DirectoryPath);
        IDurableRepository origin = await OpenAsync(first, "a").ConfigureAwait(true);
        IDurableRepository receiver = await OpenAsync(second, "b").ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        JsonElement health = await second.StartAsync().ConfigureAwait(true);
        await WaitForClusterAsync(first, second, "a").ConfigureAwait(true);
        await SaveAsync(first, ports, "b").ConfigureAwait(true);
        (Guid Selected, Guid Direct) sessions = await WaitForListenersAsync(second).ConfigureAwait(true);
        SourcePcAssignment original = await ReadAsync(origin).ConfigureAwait(true);
        await WaitForSettlementAsync(origin, receiver, original.OperationId).ConfigureAwait(true);
        await first.StopAsync().ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
            (await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("coordinator").GetString() is "b").ConfigureAwait(true);

        // 停止した A の DB で分岐の取込みと保守を終え、担当の自動再選択が先に走らないようにします。
        string scope = SourcePcAssignments.ScopePrefix + Workflow;
        SqliteRepository isolated = new(Path.Combine(first.DirectoryPath, "fork.db"));
        SourcePcAssignment other = original with { OperationId = Guid.NewGuid(), ConfirmedPeers = original.Targets };
        Assert.Equal(EOutcome.Succeeded, (await isolated.ApplyBatchAsync(other.OperationId, [new(scope, Selected, null, NodeValue.FromObject(other))]).ConfigureAwait(true)).Outcome);
        RepositorySnapshot fork = await isolated.ExportAsync().ConfigureAwait(true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistoryRetentionBoundary boundary = new(new Dictionary<ERetentionCategory, DateTimeOffset>(), new Dictionary<ERetentionCategory, DateTimeOffset>(), default, now, RetirementFormat: 1);
        Assert.False(await origin.ImportAsync(fork with { HistoryBoundary = boundary }).ConfigureAwait(true));
        using HistoryArchiveService history = new(origin);
        int checkpoints = (await history.ReadCheckpointsAsync().ConfigureAwait(true)).Count;
        await history.MaintainAsync(new(), new(), now).ConfigureAwait(true);
        Assert.Equal(checkpoints + 1, (await history.ReadCheckpointsAsync().ConfigureAwait(true)).Count);
        string[] versions = [original.OperationId.ToString("N"), other.OperationId.ToString("N")];
        Assert.Equal(versions.Order(StringComparer.Ordinal), (await origin.GetConflictsAsync(scope).ConfigureAwait(true)).Select(entry => entry.Version).Order(StringComparer.Ordinal));
        Assert.Equal(sessions, await WaitForListenersAsync(second).ConfigureAwait(true));

        await first.StartAsync().ConfigureAwait(true);
        await WaitForClusterAsync(first, second, "a").ConfigureAwait(true);
        Assert.Equal(sessions.Direct, (await WaitForListenersAsync(second).ConfigureAwait(true)).Direct);
        Assert.Empty(Listening(await first.GetAsync<JsonElement>("status").ConfigureAwait(true)));
        DurableEntry resolved = Assert.IsType<DurableEntry>(await origin.ReadAsync(scope, Selected).ConfigureAwait(true));
        Assert.Equal(versions.Order(StringComparer.Ordinal), resolved.MergedVersions);
        Assert.Equal(resolved.Version, (await receiver.ReadAsync(scope, Selected).ConfigureAwait(true))!.Version);
        Assert.Equal(health.GetProperty("instanceId").GetGuid(), Assert.Single((await ReadAsync(receiver).ConfigureAwait(true)).Targets).InstanceId);
        await ReceiveAsync(second, ports).ConfigureAwait(true);
    }

    /// <summary>停止中に担当を外して両方の履歴を期限削除し、旧版で担当本文だけが残った状態を作ります。</summary>
    /// <returns>復旧前の両方のDBで同じ操作が期限切れになったことの確認です。</returns>
    private static async Task RestoreExpiredAssignmentAsync(IDurableRepository origin, IDurableRepository receiver, SourcePcAssignment original)
    {
        string scope = SourcePcAssignments.ScopePrefix + Workflow;
        DurableEntry entry = Assert.IsType<DurableEntry>(await origin.ReadAsync(scope, Selected).ConfigureAwait(true));
        DurableReceipt removed = await origin.ApplyBatchAsync(Guid.NewGuid(), [new(scope, Selected, entry.Version, null)]).ConfigureAwait(true);
        Assert.True(await receiver.ImportAsync(await origin.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        await Task.WhenAll(MaintainAsync(origin), MaintainAsync(receiver)).ConfigureAwait(true);
        DurableReceipt restored = await origin.ApplyBatchAsync(Guid.NewGuid(), [new(scope, Selected, Assert.Single(removed.Entries).Version, entry.Value)]).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, restored.Outcome);
        Assert.True(await receiver.ImportAsync(await origin.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        foreach (IDurableRepository store in new[] { origin, receiver })
        {
            Assert.Equal(original.OperationId, (await ReadAsync(store).ConfigureAwait(true)).OperationId);
            Assert.Equal("Persistence.HistoryExpired", (await store.ReadReceiptAsync(original.OperationId).ConfigureAwait(true))?.Reason);
        }
    }

    /// <summary>優先度の高い a が復帰し、双方が同じ二つの実体を認識するまで待ちます。</summary>
    /// <returns>両Peerの参加可能な実体とCoordinatorが一致した状態です。</returns>
    private static Task WaitForClusterAsync(CorePeer first, CorePeer second, string owner)
        => CorePeer.WaitAsync(async token =>
        {
            JsonElement a = await first.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            JsonElement b = await second.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            string? current = a.GetProperty("coordinator").GetString();
            PeerInfo[] left = a.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
            PeerInfo[] right = b.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
            return string.Equals(owner, current, StringComparison.Ordinal)
                && string.Equals(current, b.GetProperty("coordinator").GetString(), StringComparison.Ordinal)
                && left.Length == 2 && left.All(peer => peer.Status == EPeerStatus.Ready && right.Any(other => other.InstanceId == peer.InstanceId && other.Status == EPeerStatus.Ready));
        });

    /// <summary>一つのWFで同じPCの別ポートに二つの受信ノードを配置します。</summary>
    /// <returns>自動実行を反映した保存の完了です。</returns>
    private static async Task SaveAsync(CorePeer peer, int[] ports, string target)
    {
        WorkflowDefinition workflow = new(Workflow, "OSC retention", [
            new("pc", "execution.pc.select", JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = new[] { "host-" + target } })),
            new(Selected, "osc.udp.receive", JsonSerializer.SerializeToElement(new { interfaceId = peer.InterfaceId, localAddress = "127.0.0.1", localPort = ports[1] }), StartOnLoad: true),
            new(Direct, "osc.udp.receive", JsonSerializer.SerializeToElement(new { interfaceId = peer.InterfaceId, localAddress = "127.0.0.1", localPort = ports[2] }), Target: new(EExecutionScope.One, [target]), StartOnLoad: true),
            new("selected-preview", "control.preview", JsonSerializer.SerializeToElement(new { mediaType = "text/plain" }), Target: new(EExecutionScope.One, SourcePeer: true)),
            new("direct-preview", "control.preview", JsonSerializer.SerializeToElement(new { mediaType = "text/plain" }), Target: new(EExecutionScope.One, SourcePeer: true)),
        ], [new("pc", "value", Selected, "$execution.pc"), new(Selected, "value", "selected-preview", "value"), new(Direct, "value", "direct-preview", "value")], Enabled: true);
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), workflow, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
    }

    /// <summary>状態表示とは別に、共有保存した担当の実体を取得します。</summary>
    /// <returns>対象の待受に対する保存済み担当です。</returns>
    private static async Task<SourcePcAssignment> ReadAsync(IDurableRepository store)
    {
        DurableEntry entry = Assert.IsType<DurableEntry>(await store.ReadAsync(SourcePcAssignments.ScopePrefix + Workflow, Selected).ConfigureAwait(true));
        return entry.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
    }

    /// <summary>過去の終了記録を数えず、各待受が一つずつ成立するのを待ちます。</summary>
    /// <returns>停止して別のセッションに置き換わっていないかを照合するための ID です。</returns>
    private static async Task<(Guid Selected, Guid Direct)> WaitForListenersAsync(CorePeer peer)
    {
        JsonElement[] nodes = [];
        await CorePeer.WaitAsync(async token =>
        {
            nodes = Listening(await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false));
            return nodes.Length == 2 && nodes.Any(node => node.GetProperty("nodeId").GetString() is Selected)
                && nodes.Any(node => node.GetProperty("nodeId").GetString() is Direct);
        }).ConfigureAwait(true);
        return (nodes.Single(node => node.GetProperty("nodeId").GetString() is Selected).GetProperty("id").GetGuid(),
            nodes.Single(node => node.GetProperty("nodeId").GetString() is Direct).GetProperty("id").GetGuid());
    }

    /// <summary>対象WFで現在受信中のノードだけを抽出します。</summary>
    /// <returns>待受ノードとセッションの情報です。</returns>
    private static JsonElement[] Listening(JsonElement status) => status.GetProperty("sources").EnumerateArray()
        .Where(source => source.GetProperty("workflowId").GetString() is Workflow && source.GetProperty("status").GetProperty("state").GetString() is "listening").ToArray();

    /// <summary>各ポートへ一回だけ送信し、再起動前の記録を成功に数えないようにします。</summary>
    /// <returns>両経路の新しいプレビューを確認した結果です。</returns>
    private static async Task ReceiveAsync(CorePeer peer, int[] ports)
    {
        NodePreviewQuery query = new(Workflow, ["selected-preview", "direct-preview"]);
        NodePreviewSnapshot[] before = await peer.GetAsync<NodePreviewSnapshot[]>("previews.list", query).ConfigureAwait(true);
        using UdpClient sender = new(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] payload = Encoding.UTF8.GetBytes("/probe\0\0,s\0\0payload\0");
        foreach (int port in ports.Skip(1))
        {
            await sender.SendAsync(payload, new IPEndPoint(IPAddress.Loopback, port)).ConfigureAwait(true);
        }
        await CorePeer.WaitAsync(async token =>
        {
            NodePreviewSnapshot[] after = await peer.GetAsync<NodePreviewSnapshot[]>("previews.list", query, token).ConfigureAwait(false);
            return after.Where(item => item.Problem is null && !before.Any(old => old.Id == item.Id)).Select(item => item.NodeId).Distinct(StringComparer.Ordinal).Count() == 2;
        }).ConfigureAwait(true);
    }
}
