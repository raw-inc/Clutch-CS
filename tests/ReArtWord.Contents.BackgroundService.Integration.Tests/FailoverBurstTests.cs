using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>受付側 B と実行先 C を稼働させたまま、選出の交代、基準点取得、連続入力を重ねます。</summary>
[Collection("Performance"), Trait("Category", "Performance")]
public sealed class FailoverBurstTests(ITestOutputHelper output)
{
    /// <summary>外部で HTTP の応答を保留し、処理の途中で交代と基準点取得を終えたことを確認します。</summary>
    /// <returns>交代を挟まない対照と同様に、配送済みの要求が再実行されず保存待ちが解消することの検証です。</returns>
    [Fact]
    public async Task CheckpointsDuringRepeatedHandoffsKeepEveryReceiptAsync()
    {
        FailoverCluster cluster = new(output, "abc", 241);
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverDispatch dispatch = new(cluster);
        using UdpClient sink = new(new IPEndPoint(IPAddress.Loopback, 0));
        await cluster.StartAsync("abc");
        await cluster.JoinAsync();
        await dispatch.InstallAsync(false);
        using HistoryArchiveService history = new(cluster.Store("c"));
        List<string> effects = [];
        RemoteExecutionRequest? previous = null;
        const string baseline = "control";
        const string leave = "leave";
        const string rejoin = "return";
        const string repeat = "leave-again";
        foreach (string phase in new[] { baseline, leave, rejoin, repeat })
        {
            await dispatch.SendAsync(phase);
            Guid running = await dispatch.AcceptAsync("c", phase);
            effects.Add(phase);
            if (phase is leave or repeat)
            {
                await cluster.StopAsync("a");
            }
            else if (phase is rejoin)
            {
                await cluster.StartAsync("a");
            }
            await cluster.JoinAsync();
            await FailoverState.WriteAsync(cluster, "b", phase, effects.Count);

            // 旧要求を同じ配送 ID で照会します。副作用が繰り返されると次の受信列に前の値が混入します。
            if (previous is not null)
            {
                Assert.Equal(EOutcome.Succeeded, (await cluster["b"].PostAsync<NodeResult>("nodes.execute", previous)).Outcome);
            }
            int before = (await history.ReadCheckpointsAsync()).Count;
            cluster.Trace(new { phase, running, before, resources = cluster.Sample("c") });
            Stopwatch elapsed = Stopwatch.StartNew();
            HistoryArchiveService? capture = phase is baseline ? null
                                                               : history;
            previous = await SendBurstAsync(cluster, sink, phase, capture);
            if (phase is not baseline)
            {
                Assert.True(before < (await history.ReadCheckpointsAsync()).Count);
            }
            double burstMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            JsonElement state = await cluster["c"].GetAsync<JsonElement>("status");
            Assert.Contains(running, state.GetProperty("runningNodes").EnumerateArray().Select(item => item.GetGuid()));
            await dispatch.ReplyAsync("c", phase);
            ExecutionReport report = await dispatch.CompleteAsync(phase);
            Assert.Equal(EOutcome.Succeeded, report.Outcome);
            await dispatch.VerifyAsync(report, effects.ToArray(), []);
            JsonElement stats = (await cluster["c"].GetAsync<JsonElement>("status")).GetProperty("runtimeReceipts");
            cluster.Trace(new { phase, burstMilliseconds, totalMilliseconds = elapsed.Elapsed.TotalMilliseconds, stats,
                checkpoints = (await history.ReadCheckpointsAsync()).Count, resources = cluster.Sample("c") });

            Assert.InRange(stats.GetProperty("peakPending").GetInt32(), 1, 512);
            Assert.Equal(0, stats.GetProperty("slotLimitRejections").GetInt64());
            Assert.Equal(0, stats.GetProperty("knownRequestLimitRejections").GetInt64());
            Assert.Equal(JsonValueKind.Null, stats.GetProperty("problem").ValueKind);
        }
        Assert.Equal(0, sink.Available);
    }

    /// <summary>並列の要求は完了順を仮定せず、送信した識別子と実際の出力を一件ずつ照合します。</summary>
    /// <returns>交代後に同じ配送結果を取得するための先頭の要求です。</returns>
    private static async Task<RemoteExecutionRequest> SendBurstAsync(FailoverCluster cluster, UdpClient sink, string phase, HistoryArchiveService? history)
    {
        JsonElement settings = JsonSerializer.SerializeToElement(new
        {
            interfaceId = cluster["c"].InterfaceId, localAddress = "127.0.0.1", remoteAddress = "127.0.0.1", remotePort = ((IPEndPoint)sink.Client.LocalEndPoint!).Port,
        });

        string[] inputs = Enumerable.Range(0, 8).Select(index => FormattableString.Invariant($"{phase}-{index}")).ToArray();
        RemoteExecutionRequest[] requests = inputs.Select(text => new RemoteExecutionRequest(OperationIdentity.CreateExecution(), Guid.NewGuid(), "burst", "test",
            new("send", "udp.send", settings, Target: new(EExecutionScope.One, ["c"])),
            new Dictionary<string, NodeValue>(StringComparer.Ordinal) { ["value"] = NodeValue.FromObject(text) },
            "c", cluster.Instance("c"), DateTimeOffset.UtcNow.AddMinutes(1), BufferedReceipt: true, ReceiptId: Guid.CreateVersion7())).ToArray();
        cluster.Trace(new { phase, inputs, deliveries = requests.Select(request => request.DeliveryId) });
        Task<NodeResult[]> burst = Task.WhenAll(requests.Select(request => cluster["b"].PostAsync<NodeResult>("nodes.execute", request)));
        if (history is not null)
        {
            await Task.WhenAll(burst, history.MaintainAsync(new(), new(CheckpointEvents: 1), DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        NodeResult[] results = await burst.ConfigureAwait(false);
        Assert.All(results, result => Assert.True(result.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(result, ContractJson.Options)));
        List<string> received = [];
        await cluster.UntilAsync("burst " + phase, async token =>
        {
            while (0 < sink.Available)
            {
                received.Add(Encoding.UTF8.GetString((await sink.ReceiveAsync(token).ConfigureAwait(false)).Buffer));
            }
            return inputs.Length <= received.Count;
        }).ConfigureAwait(false);
        cluster.Trace(new { phase, received });
        Assert.Equal(inputs.Order(StringComparer.Ordinal), received.Order(StringComparer.Ordinal));
        return requests[0];
    }
}
