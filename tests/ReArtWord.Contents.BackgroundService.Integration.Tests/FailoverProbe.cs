using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

/// <summary>試験側のソケットを全停止中も維持し、実行履歴と外部に届いたデータを別々に検査します。</summary>
internal sealed class FailoverProbe(FailoverCluster cluster) : IDisposable
{
    internal const string Workflow = "handoff";
    private const string Input = "input";
    private const string Output = "output";
    private const string All = "all";
    private readonly UdpClient receiver = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient sender = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly HashSet<Guid> observed = [];
    private readonly List<string> sent = [];
    private readonly List<string> arrived = [];

    /// <summary>一台だけの UDP 入力と、候補全員に必要な待受を同じ選択から作ります。</summary>
    /// <returns>実 Core の設定保存と自動開始の反映結果です。</returns>
    internal async Task InstallAsync(string candidates, string? executionPeer = null, bool waitForAssignment = true)
    {
        CorePeer first = cluster["a"];
        string[] hosts = candidates.Select(letter => "host-" + letter).ToArray();
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        TargetDefinition destination = executionPeer is null ? new(EExecutionScope.One, SourcePeer: true)
                                                             : new(EExecutionScope.One, [executionPeer]);
        WorkflowDefinition definition = new(Workflow, "Handoff", [
            new("pc", PcSelectionPorts.SelectNode, JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = hosts })),

            // 各待受に別のポートを割り当て、二重起動を OS のポート競合で隠さないようにします。
            new(Input, "udp.receive", JsonSerializer.SerializeToElement(new { interfaceId = first.InterfaceId, localAddress = "127.0.0.1", localPort = 0 }), StartOnLoad: true),
            new(Output, "udp.send", JsonSerializer.SerializeToElement(new { interfaceId = first.InterfaceId, localAddress = "127.0.0.1", remoteAddress = "127.0.0.1", remotePort = port }), Target: destination),
            new(All, "scheduling.timer", JsonSerializer.SerializeToElement(new { mode = "once", at = "2099-01-01T00:00:00Z" }), StartOnLoad: true, PcExecution: EPcExecutionMode.All),
        ], [new("pc", "value", Input, PcSelectionPorts.Execution), new("pc", "value", All, PcSelectionPorts.Execution), new(Input, "value", Output, "value")], Enabled: true)
        {
            // 担当交代の試験では、合流後の確認中も待ち受けが一台以下であることを検証します。
            WaitForListenerAssignmentOnRejoin = waitForAssignment,
        };

        WorkflowSaveResult saved = await first.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(false);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
    }

    /// <summary>単一担当と全対象の両方を各実体で照合し、参加情報だけが先に戻った段階と区別します。</summary>
    /// <returns>実際に UDP 入力を受け付けている実体とポートです。</returns>
    internal async Task<SourceExecutionInfo> OwnerAsync(string owner, string candidates, bool waitingForConfirmation = false)
    {
        SourceExecutionInfo? listener = null;
        await cluster.UntilAsync("listener " + owner, async token =>
        {
            FailoverCluster.Observation[] views = await cluster.ObserveAsync(token).ConfigureAwait(false);
            if (!views.All(view => cluster.Participating(view, waitingForConfirmation)) || views.Any(item => item.SourceProblems.GetArrayLength() != 0))
            {
                return false;
            }
            SourceExecutionInfo[] active = views.SelectMany(item => item.Listening).Where(item => item.WorkflowId is Workflow).ToArray();
            listener = active.SingleOrDefault(item => item.NodeId is Input);
            return listener is not null && string.Equals(owner, listener.PeerId, StringComparison.Ordinal)
                && candidates.Select(letter => letter.ToString()).Order(StringComparer.Ordinal).SequenceEqual(active.Where(item => item.NodeId is All).Select(item => item.PeerId).Order(StringComparer.Ordinal));
        }).ConfigureAwait(false);
        await CheckAssignmentAsync(Input, owner, candidates).ConfigureAwait(false);
        await CheckAssignmentAsync(All, candidates, candidates).ConfigureAwait(false);
        return listener!;
    }

    /// <summary>担当版が全員に届き、その担当を引き受け得る各実体が確認に含まれたことを照合します。</summary>
    /// <returns>選択結果、保存した操作の証明、競合と予約の検査です。</returns>
    private async Task CheckAssignmentAsync(string node, string targets, string candidates)
    {
        string scope = SourcePcAssignments.ScopePrefix + Workflow;
        DurableEntry? first = null;
        await cluster.UntilAsync("assignment " + node, async token =>
        {
            DurableEntry?[] entries = await Task.WhenAll(cluster.Live.Select(id => cluster.Store(id).ReadAsync(scope, node, token).AsTask())).ConfigureAwait(false);
            first = entries[0];
            if (first?.Value is null || entries.Any(entry => !string.Equals(entry?.Version, first.Version, StringComparison.Ordinal)))
            {
                return false;
            }
            SourcePcAssignment current = first.Value.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
            return targets.Select(letter => cluster.Instance(letter.ToString())).Order().SequenceEqual(current.Targets.Select(item => item.InstanceId).Order())
                && candidates.All(letter => current.ConfirmedPeers.Any(peer => peer.InstanceId == cluster.Instance(letter.ToString())));
        }).ConfigureAwait(false);
        SourcePcAssignment assignment = first!.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
        cluster.Trace(new { node, first.Version, assignment.OperationId, targets, confirmed = assignment.ConfirmedPeers.Select(item => item.InstanceId) });
        foreach (string id in cluster.Live)
        {
            IDurableRepository store = cluster.Store(id);
            Assert.Equal(ContractJson.Hash(first), ContractJson.Hash(await store.ReadAsync(scope, node).ConfigureAwait(false)));
            Assert.Empty(await store.GetConflictsAsync(scope).ConfigureAwait(false));
            Assert.False(await store.HasPendingWriteAsync(scope, node).ConfigureAwait(false));
            Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(assignment.OperationId).ConfigureAwait(false))?.Outcome);
        }
    }

    /// <summary>同じ内容を複数回送る場合も、入力ごとに別の実行 ID と出力を一件ずつ要求します。</summary>
    /// <returns>待受・実行担当・出力を照合した操作 ID です。</returns>
    internal async Task<Guid> SendAsync(SourceExecutionInfo source, string text, string target)
    {
        CorePeer peer = cluster[source.PeerId];
        ExecutionReport[] before = await ReportsAsync(peer).ConfigureAwait(false);
        sent.Add(text);
        await sender.SendAsync(Encoding.UTF8.GetBytes(text), IPEndPoint.Parse(source.Status.Message!)).ConfigureAwait(false);
        ExecutionReport? report = null;
        await cluster.UntilAsync("output " + text, async token =>
        {
            await CollectAsync(token).ConfigureAwait(false);
            ExecutionReport[] after = await ReportsAsync(peer, token).ConfigureAwait(false);
            report = after.SingleOrDefault(item => before.All(old => old.Id != item.Id));
            return report is not null && sent.Count <= arrived.Count;
        }).ConfigureAwait(false);
        cluster.Trace(new { input = text, source.PeerId, session = source.Id, report!.Id, report.Outcome, target, outputs = arrived.ToArray() });
        Assert.True(observed.Add(report.Id));
        Assert.Equal(EOutcome.Succeeded, report.Outcome);
        TargetNodeResult received = Assert.Single(report.Nodes.Single(node => node.NodeId is Input).Targets);
        Assert.Equal(source.PeerId, received.PeerId);
        TargetNodeResult effect = Assert.Single(report.Nodes.Single(node => node.NodeId is Output).Targets);
        Assert.Equal(target, effect.PeerId);
        Assert.Equal(EOutcome.Succeeded, effect.Result.Outcome);
        Assert.Equal(sent, arrived);
        return report.Id;
    }

    /// <summary>失われた実体からの再送が、次の正常な出力の後に届いた場合も検出します。</summary>
    /// <returns>全入力と独立した出力記録の比較です。</returns>
    internal async Task VerifyAsync()
    {
        await CollectAsync().ConfigureAwait(false);
        Assert.Equal(sent, arrived);
        Assert.Equal(sent.Count, observed.Count);
    }

    /// <summary>試験専用の送受信ソケットを閉じます。</summary>
    public void Dispose()
    {
        sender.Dispose();
        receiver.Dispose();
    }

    /// <summary>停止通知を入力と誤認せず、受信値を持つ完了記録だけを取得します。</summary>
    /// <returns>この試験の UDP 入力を処理した履歴です。</returns>
    private static async Task<ExecutionReport[]> ReportsAsync(CorePeer peer, CancellationToken cancellationToken = default)
    {
        ExecutionHistoryPage history = await peer.GetAsync<ExecutionHistoryPage>("executions.list", cancellationToken).ConfigureAwait(false);
        return history.Entries.Select(item => item.Report).OfType<ExecutionReport>().Where(item => item.WorkflowId is Workflow
            && item.Nodes.Any(node => node.NodeId is Input && node.Targets.Any(target => target.Result.Outputs.ContainsKey("value")))).ToArray();
    }

    /// <summary>試験プロセスだけが受け取る外部出力を到着順に記録します。</summary>
    /// <returns>その時点で受信済みの出力の収集です。</returns>
    private async Task CollectAsync(CancellationToken cancellationToken = default)
    {
        while (0 < receiver.Available)
        {
            UdpReceiveResult packet = await receiver.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            arrived.Add(Encoding.UTF8.GetString(packet.Buffer));
        }
    }
}
