using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>参加通知、担当の確定、実際の UDP 待ち受け開始を別々に進めます。</summary>
public sealed class ListenerHandoffProcessTests(ITestOutputHelper output)
{
    /// <summary>先に Ready になった候補から開始を確認できなくても、現担当は次の信号を処理できます。</summary>
    /// <returns>引き継ぎ中も旧担当から実際に出力され、正常な後任の参加後は一台だけで受信することの確認です。</returns>
    [Fact]
    public async Task ReadyPeerWithoutAListenerCannotInterruptInputAsync()
    {
        FailoverCluster cluster = new(output, "ab");
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverProbe probe = new(cluster);
        await cluster.StartAsync("ab");
        await cluster.JoinAsync();
        await probe.InstallAsync("ab", waitForAssignment: false);
        await probe.OwnerAsync("a", "ab");
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        SourceExecutionInfo survivor = await probe.OwnerAsync("b", "b");
        await probe.SendAsync(survivor, "before", "b");

        await CheckUnavailableOwnerAsync(cluster, probe, survivor);
        await cluster.SurvivorsAsync();
        Assert.Equal(survivor.Id, (await probe.OwnerAsync("b", "b")).Id);
        await cluster.StartAsync("a");

        // B が止まった後に A を照会すれば、観測の順序だけで両方停止と誤認しません。
        // 一時的な重複は許しますが、引き継ぎ中に受信できる PC がなくなることは許しません。
        await cluster.UntilAsync("handoff to a", async token =>
        {
            FailoverCluster.Observation previous = await cluster.ReadAsync("b", token).ConfigureAwait(false);
            FailoverCluster.Observation next = await cluster.ReadAsync("a", token).ConfigureAwait(false);
            bool kept = previous.Listening.Any(input => input.Id == survivor.Id);
            bool ready = next.Listening.Any(input => string.Equals(input.WorkflowId, FailoverProbe.Workflow, StringComparison.Ordinal) && input.NodeId is "input");
            Assert.True(kept || ready);
            return !kept && ready;
        });

        await cluster.JoinAsync();
        SourceExecutionInfo owner = await probe.OwnerAsync("a", "ab");
        await probe.SendAsync(owner, "after", "a");
        await probe.VerifyAsync();
    }

    /// <summary>後任の通信と保存は実物を使い、入力ノードだけは開始しません。</summary>
    /// <returns>担当保存の前後の両方で、同じセッションから出力できたことの確認です。</returns>
    private static async Task CheckUnavailableOwnerAsync(FailoverCluster cluster, FailoverProbe probe, SourceExecutionInfo survivor)
    {
        string directory = Path.Combine(cluster["b"].DirectoryPath, "joining");
        SqliteRepository store = new(Path.Combine(directory, "joining.db"));
        PeerCluster joining = new(new(cluster.ClusterId, "joining", "host-a", "127.0.0.1", "127.255.255.255", cluster.ClusterPort, 110, false, directory), store)
        {
            ReadinessCheck = _ => ValueTask.FromResult(true),
        };

        await using ConfiguredAsyncDisposable lifetime = joining.ConfigureAwait(true);
        TaskCompletionSource<ClusterRequest> inspected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> checks = [];
        joining.RegisterInspection("source.assignment.listening", (request, _) =>
        {
            // 同じ要求の再配送ではなく、未受信の応答後にも旧担当が再照会したことを確認します。
            if (checks.TryAdd(request.Id, 0) && 1 < checks.Count)
            {
                inspected.TrySetResult(request);
            }
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(false)));
        });

        await joining.StartAsync().ConfigureAwait(false);
        await cluster.UntilAsync("rejoining", async token =>
        {
            FailoverCluster.Observation b = Assert.Single(await cluster.ObserveAsync(token).ConfigureAwait(false));
            Assert.Equal(survivor.Id, Assert.Single(b.Listening, item => item.NodeId is "input").Id);
            return b.Owner is "joining" && joining.CoordinatorId is "joining"
                && joining.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) == 2
                && b.SourceProblems.EnumerateArray().Any(item => item.GetProperty("reasonCode").GetString() is "source.handoffListening");
        }).ConfigureAwait(false);

        await probe.SendAsync(survivor, "pending", "b").ConfigureAwait(false);
        string scope = SourcePcAssignments.ScopePrefix + FailoverProbe.Workflow;
        DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(scope, "input").ConfigureAwait(false));
        PeerInfo[] members = joining.GetPeers().Where(peer => peer.Status == EPeerStatus.Ready).ToArray();
        PeerInfo selected = Assert.Single(members, peer => peer.InstanceId == joining.LocalInstanceId);
        SourcePcAssignment chosen = current.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)! with
        {
            OperationId = Guid.NewGuid(), ConfirmedPeers = members, Targets = [selected],
        };

        DurableReceipt receipt = await joining.ReplicateFixedAsync(chosen.OperationId, [new(scope, "input", current.Version, NodeValue.FromObject(chosen))], members).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, receipt.Outcome);
        await cluster.UntilAsync("query successor", _ => Task.FromResult(inspected.Task.IsCompletedSuccessfully)).ConfigureAwait(false);
        ClusterRequest request = await inspected.Task.ConfigureAwait(false);
        Assert.Equal(chosen.OperationId, request.Payload.Json.GetProperty("Operation").GetGuid());
        Assert.Equal(joining.LocalInstanceId, request.TargetInstanceId);
        await probe.SendAsync(survivor, "confirmed-but-not-listening", "b").ConfigureAwait(false);
        FailoverCluster.Observation active = Assert.Single(await cluster.ObserveAsync().ConfigureAwait(false));
        Assert.Equal(survivor.Id, Assert.Single(active.Listening, item => item.NodeId is "input").Id);
    }
}
