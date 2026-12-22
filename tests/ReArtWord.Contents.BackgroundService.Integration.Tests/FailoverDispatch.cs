using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.History;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>B が受けた一つの入力を各実行先へ配送し、外部の POST 到着と各 Core の完了を区別します。</summary>
internal sealed class FailoverDispatch(FailoverCluster cluster) : IDisposable
{
    private const string Workflow = "delivery";
    private const string Input = "inbox";
    private readonly ControlledHttpEndpoint first = new();
    private readonly ControlledHttpEndpoint second = new();
    private readonly HashSet<Guid> seen = [];
    private readonly HashSet<Guid> executions = [];
    private readonly Dictionary<string, List<string>> delivered = new(StringComparer.Ordinal);
    private Guid listener;
    private bool singleChoice;
    private string? revision;

    /// <summary>複数対象では接続先を分け、一方への送信を他方の成功に数えません。</summary>
    /// <returns>自動起動した B の受信セッションの確認です。</returns>
    internal async Task InstallAsync(bool two, bool any = false, string? requireAvailable = null, bool manual = false)
    {
        CorePeer peer = cluster["b"];
        List<NodeDefinition> nodes = [new(Input, "udp.receive", JsonSerializer.SerializeToElement(new
        {
            interfaceId = peer.InterfaceId, localAddress = "127.0.0.1", localPort = 0,
        }), Target: new(EExecutionScope.One, ["b"]), StartOnLoad: true)];
        singleChoice = any;
        if (manual)
        {
            nodes[0] = new(Input, "control.button", JsonSerializer.SerializeToElement(new { }), Target: new(EExecutionScope.One, ["b"]));
        }
        List<WireDefinition> wires = [];
        void Add(string target, ControlledHttpEndpoint endpoint)
        {
            TargetDefinition targets = any ? new(EExecutionScope.Any, ["c", "d"])
                                           : new(EExecutionScope.One, [target]);

            // 固定配送は相手の停止を証明できないため、応答がなければ結果不明です。
            // 未開始を検証する対象では候補を一台に絞り、配送前に選択が成立しない状態を作ります。
            if (string.Equals(requireAvailable, target, StringComparison.Ordinal))
            {
                targets = new(EExecutionScope.Any, [target]);
            }
            nodes.Add(new(target, "http.request", JsonSerializer.SerializeToElement(new
            {
                interfaceId = peer.InterfaceId, localAddress = "127.0.0.1", url = endpoint.Url, method = "POST", authentication = "none", responseBodyFormat = "text", timeoutMs = 0,
            }), Target: targets));
            wires.Add(new(Input, "value", target, "value"));
        }
        Add("c", first);
        if (two)
        {
            Add("d", second);
        }
        WorkflowDefinition definition = new(Workflow, "Target confirmation", nodes, wires, Enabled: true);
        WorkflowSaveResult saved = await cluster["a"].PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(false);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
        revision = Assert.IsType<string>(saved.Revision);
        await cluster.UntilAsync("delivery activation", async token =>
        {
            JsonElement state = await peer.GetAsync<JsonElement>("workflows.read", definition.Id, token).ConfigureAwait(false);
            return string.Equals(state.GetProperty("effectiveRevision").GetString(), revision, StringComparison.Ordinal);
        }).ConfigureAwait(false);

        if (!manual)
        {
            listener = (await ListenerAsync().ConfigureAwait(false)).Id;
        }
    }

    /// <summary>終了通知を受け取れないケースでは、起動と再照会に同じ操作 ID を使用します。</summary>
    /// <returns>B 上の同じ入力を起点とした手動実行の要求です。</returns>
    internal WorkflowRunRequest Request(string input) => new(Guid.NewGuid(), Workflow, revision, Input,
        Inputs: new Dictionary<string, NodeValue>(StringComparer.Ordinal) { ["value"] = NodeValue.FromObject(input) });

    /// <summary>各段階で現在の待受を照合し、前の要求が届かなかった場合でも自動で再送しません。</summary>
    /// <returns>試験用ループバックからの一回の入力です。</returns>
    internal async Task SendAsync(string text)
    {
        SourceExecutionInfo session = await ListenerAsync().ConfigureAwait(false);
        Assert.Equal(listener, session.Id);
        cluster.Trace(new { input = text, listener, instance = cluster.Instance("b") });
        using UdpClient sender = new(new IPEndPoint(IPAddress.Loopback, 0));
        await sender.SendAsync(Encoding.ASCII.GetBytes(text), IPEndPoint.Parse(session.Status.Message!)).ConfigureAwait(false);
    }

    /// <summary>実行先が POST を送った後、HTTP 応答を返さずその要求の処理中に停止できるようにします。</summary>
    /// <returns>当該実体が処理中のノード ID です。</returns>
    internal async Task<Guid> AcceptAsync(string target, string text)
    {
        ControlledHttpEndpoint endpoint = Endpoint(target);
        string? actual = null;
        await cluster.UntilAsync("POST " + target + " " + text, async token =>
        {
            if (!endpoint.Pending)
            {
                return false;
            }
            actual = await endpoint.AcceptAsync(token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        Assert.Equal(text, actual);
        JsonElement status = await cluster[target].GetAsync<JsonElement>("status").ConfigureAwait(false);
        Guid id = Assert.Single(status.GetProperty("runningNodes").EnumerateArray()).GetGuid();
        Assert.True(executions.Add(id));
        if (!delivered.TryGetValue(target, out List<string>? values))
        {
            values = [];
            delivered.Add(target, values);
        }
        values.Add(text);
        cluster.Trace(new { target, instance = cluster.Instance(target), id, text, count = values.Count });
        return id;
    }

    /// <summary>受付側の集約結果とは別に、外部応答を持つ実行先の完了記録を確認します。</summary>
    /// <returns>この入力と対象だけに対応する配送 ID です。</returns>
    internal async Task<string> ReplyAsync(string target, string text)
    {
        string body = target + "-" + text;
        await Endpoint(target).ReplyAsync(body).ConfigureAwait(false);
        string? key = null;
        await cluster.UntilAsync("receipt " + body, async token =>
        {
            IReadOnlyList<DurableEntry> records = await cluster.Store(target).ListAsync("cluster:bounded-request-receipts:receipts:" + target, token).ConfigureAwait(false);
            key = records.SingleOrDefault(entry => Matches(entry, body))?.Key;
            return key is not null;
        }).ConfigureAwait(false);
        cluster.Trace(new { target, delivery = key, body });
        return key!;
    }

    /// <summary>入力ごとに一つの実行履歴を読み、未完了の別入力や以前の結果と混ぜません。</summary>
    /// <returns>実行先ごとの結果を持つ実行記録です。</returns>
    internal async Task<ExecutionReport> CompleteAsync(string text)
    {
        ExecutionReport? report = null;
        await cluster.UntilAsync("report " + text, async token =>
        {
            ExecutionHistoryPage page = await cluster["b"].GetAsync<ExecutionHistoryPage>("executions.list", token).ConfigureAwait(false);
            report = page.Entries.Select(item => item.Report).OfType<ExecutionReport>().SingleOrDefault(item => item.WorkflowId is Workflow && !seen.Contains(item.Id)
                && item.Nodes.Any(node => node.NodeId is Input && node.Targets.Any(result => result.Result.Outputs.TryGetValue("value", out NodeValue? value)
                    && string.Equals(Encoding.ASCII.GetString(value.Binary.Span), text, StringComparison.Ordinal))));
            return report is not null;
        }).ConfigureAwait(false);
        Assert.True(seen.Add(report!.Id));
        cluster.Trace(new { report.Id, report.Outcome, targets = report.Nodes.SelectMany(node => node.Targets).Select(item => new { item.PeerId, item.Result.Outcome, item.Result.ReasonCode }) });
        return report;
    }

    /// <summary>再参加時には同じ ID で結果を読み、同じ入力をもう一度開始しません。</summary>
    /// <returns>交代前の処理結果、実際の出力回数、待受の同一性と実行枠の解放の確認です。</returns>
    internal async Task VerifyAsync(ExecutionReport original, string[] c, string[] d)
    {
        ExecutionHistoryPage page = await cluster["b"].GetAsync<ExecutionHistoryPage>("executions.list").ConfigureAwait(false);
        ExecutionReport result = page.Entries.Select(item => item.Report).OfType<ExecutionReport>().Single(item => item.Id == original.Id);
        Assert.Equal(ContractJson.Hash(original), ContractJson.Hash(result));
        if (listener != Guid.Empty)
        {
            Assert.Equal(listener, (await ListenerAsync().ConfigureAwait(false)).Id);
        }
        Assert.Equal(c, delivered.GetValueOrDefault("c") ?? []);
        Assert.Equal(d, delivered.GetValueOrDefault("d") ?? []);
        Assert.False(first.Pending || second.Pending);
        foreach (string id in cluster.Live)
        {
            await cluster.UntilAsync("drain " + id, async token =>
            {
                JsonElement status = await cluster[id].GetAsync<JsonElement>("status", token).ConfigureAwait(false);
                JsonElement receipts = status.GetProperty("runtimeReceipts");
                return status.GetProperty("runningNodes").GetArrayLength() == 0 && receipts.GetProperty("running").GetInt32() == 0
                    && receipts.GetProperty("pending").GetInt32() == 0 && receipts.GetProperty("retainedBytes").GetInt64() == 0;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>停止した実行先に接続していたソケットも試験の終了時に解放します。</summary>
    public void Dispose()
    {
        first.Dispose();
        second.Dispose();
    }

    /// <summary>実際の応答本文と成功を確認し、別の処理の受付記録は数えません。</summary>
    /// <returns>指定の POST に対応する完了記録かどうかです。</returns>
    private static bool Matches(DurableEntry entry, string body)
    {
        ClusterResponse? receipt = entry.Value!.Json.GetProperty("Response").Deserialize<ClusterResponse>();
        return receipt?.Value?.Json.Deserialize<NodeResult>() is { Outcome: EOutcome.Succeeded } result
            && result.Outputs.TryGetValue("body", out NodeValue? response) && string.Equals(body, response.Json.GetString(), StringComparison.Ordinal);
    }

    /// <summary>応答を止めたままプロセスを終了したときは、接続を解放しても同じ待受先を維持します。</summary>
    internal void Drop(string target) => Endpoint(target).Disconnect();

    /// <summary>実行先ごとに固定した記録先です。</summary>
    /// <returns>試験の終了まで独立して残る HTTP 待受です。</returns>
    private ControlledHttpEndpoint Endpoint(string target)
    {
        const string primary = "c";
        return singleChoice || target is primary ? first
                                                 : second;
    }

    /// <summary>同時に起動しているセッションを全員に照会します。</summary>
    /// <returns>唯一の受付担当 B が実際に開いた待受です。</returns>
    private async Task<SourceExecutionInfo> ListenerAsync()
    {
        SourceExecutionInfo? active = null;
        await cluster.UntilAsync("inbox", async token =>
        {
            FailoverCluster.Observation[] views = await cluster.ObserveAsync(token).ConfigureAwait(false);
            active = views.SelectMany(view => view.Listening).SingleOrDefault(item => item.WorkflowId is Workflow && item.NodeId is Input);
            return active?.PeerId is "b";
        }).ConfigureAwait(false);
        return active!;
    }
}
