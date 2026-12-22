using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>無効化した入力の担当だけが分岐した DB を、独立した Core で再合流させます。</summary>
public sealed class InactiveListenerRejoinTests
{
    private static readonly string[] hosts = ["host-a", "host-b"];
    private const string Workflow = "inactive-rejoin";
    private const string Node = "receiver";
    private static string Scope => SourcePcAssignments.ScopePrefix + Workflow;

    /// <summary>起動順にかかわらず、担当の履歴を整理するために待ち受けを開始する必要がないことを確認します。</summary>
    /// <returns>旧版の再取込みと明示的な有効化後の担当を含む実プロセス試験です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileWithoutActivatingAsync(bool reverse)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer a = new(cluster, "a", port, true, "host-a", 100);
        CorePeer b = new(cluster, "b", port, false, "host-b", 90);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = a.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = b.ConfigureAwait(true);
        await a.StartAsync();
        await b.StartAsync();
        await JoinedAsync(a, b);
        WorkflowDefinition input = new(Workflow, "UDP", [
            new("pc", PcSelectionPorts.SelectNode, JsonSerializer.SerializeToElement(new { mode = "selected", hostIds = hosts })),
            new(Node, "udp.receive", JsonSerializer.SerializeToElement(new { interfaceId = a.InterfaceId, localAddress = "127.0.0.1", localPort = 0 }), StartOnLoad: true),
        ], [new("pc", "value", Node, PcSelectionPorts.Execution)], Enabled: true);
        string initial = await SaveAsync(a, input, null);
        IDurableRepository left = await HistoryRetentionFixture.OpenAsync(a, "a");
        IDurableRepository right = await HistoryRetentionFixture.OpenAsync(b, "b");
        await CorePeer.WaitAsync(async token => Count(await a.GetAsync<JsonElement>("status", token).ConfigureAwait(false), Workflow) == 1);
        DurableEntry original = Assert.IsType<DurableEntry>(await left.ReadAsync(Scope, Node));
        SourcePcAssignment assignment = original.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
        await HistoryRetentionFixture.WaitForSettlementAsync(left, right, assignment.OperationId);
        string disabled = await SaveAsync(a, input with { Enabled = false }, initial);
        await SaveAsync(a, input with { Id = "unrelated" }, null);
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement status = await a.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            return Count(status, Workflow) == 0 && Count(status, "unrelated") == 1
                && string.Equals((await right.ReadAsync("workflow.activation", Workflow, token).ConfigureAwait(false))?.Value?.Json.Deserialize<StoredWorkflow>()?.Revision, disabled, StringComparison.Ordinal);
        });

        await b.StopAsync();
        await a.StopAsync();

        // 共有済みの親版から、各 Peer が自分の実体を選んだ履歴を作ります。
        string first = await ForkAsync(left, assignment, "a");
        string second = await ForkAsync(right, assignment, "b");
        RepositorySnapshot prior = await right.ExportAsync();
        if (reverse)
        {
            await b.StartAsync();
            await a.StartAsync();
        }
        else
        {
            await a.StartAsync();
            await b.StartAsync();
        }
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement one = await a.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            JsonElement two = await b.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            Assert.Equal(0, Count(one, Workflow) + Count(two, Workflow));
            return Ready(one) && Ready(two) && Count(one, "unrelated") + Count(two, "unrelated") == 1
                && (await left.ReadAsync(Scope, Node, token).ConfigureAwait(false)) is { Value: null, MergedVersions.Count: 2 }
                && (await right.ReadAsync(Scope, Node, token).ConfigureAwait(false)) is { Value: null, MergedVersions.Count: 2 };
        });

        DurableEntry retired = Assert.IsType<DurableEntry>(await left.ReadAsync(Scope, Node));
        Assert.Equal(new[] { first, second }.Order(), retired.MergedVersions!.Order());
        Assert.Empty(await left.GetConflictsAsync(Scope));
        Assert.Empty(await right.GetConflictsAsync(Scope));
        await b.StopAsync();
        await a.StopAsync();
        await HistoryRetentionFixture.MaintainAsync(left);
        await left.ImportAsync(prior);
        Assert.Empty(await left.GetConflictsAsync(Scope));
        Assert.Equal(retired.Version, (await left.ReadAsync(Scope, Node))?.Version);
        await a.StartAsync();
        await b.StartAsync();
        await JoinedAsync(a, b);
        Assert.Equal(0, Count(await a.GetAsync<JsonElement>("status"), Workflow) + Count(await b.GetAsync<JsonElement>("status"), Workflow));

        // 旧履歴の有無が異なっても、利用者が以前と同じ内容に戻す操作を受け付けます。
        Assert.Null(await left.ReadAsync("workflow.history:" + Workflow, initial));
        Assert.NotNull(await right.ReadAsync("workflow.history:" + Workflow, initial));
        Assert.Equal(initial, await SaveAsync(a, input, disabled));
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement one = await a.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            JsonElement two = await b.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            return Count(one, Workflow) + Count(two, Workflow) == 1 && Count(one, "unrelated") + Count(two, "unrelated") == 1;
        });

        SourcePcAssignment next = (await left.ReadAsync(Scope, Node))!.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
        PeerInfo[] peers = (await a.GetAsync<JsonElement>("status")).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        Assert.Equal(peers.Select(item => item.InstanceId).Order(), next.ConfirmedPeers.Select(item => item.InstanceId).Order());
        Assert.Contains(peers, peer => peer.InstanceId == Assert.Single(next.Targets).InstanceId);
    }

    /// <summary>確認対象を現在参加中の二台に限定します。</summary>
    /// <returns>両方が Ready で担当が A なら true です。</returns>
    private static bool Ready(JsonElement status)
        => status.GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options) is { Length: 2 } members
            && members.All(item => item.Status == EPeerStatus.Ready) && status.GetProperty("coordinator").GetString() is "a";

    /// <summary>片側だけが認識した状態では次の操作へ進めません。</summary>
    /// <returns>両側の参加確認です。</returns>
    private static Task JoinedAsync(CorePeer a, CorePeer b) => CorePeer.WaitAsync(async token =>
        Ready(await a.GetAsync<JsonElement>("status", token).ConfigureAwait(false)) && Ready(await b.GetAsync<JsonElement>("status", token).ConfigureAwait(false)));

    /// <summary>終了済みの履歴を除きます。</summary>
    /// <returns>対象の受信待ちセッション数です。</returns>
    private static int Count(JsonElement status, string id) => status.GetProperty("sources").EnumerateArray().Count(item =>
        string.Equals(item.GetProperty("workflowId").GetString(), id, StringComparison.Ordinal) && item.GetProperty("status").GetProperty("state").GetString() is "listening");

    /// <summary>同じ入力を版指定で切り替えます。</summary>
    /// <returns>反映に成功した保存版です。</returns>
    private static async Task<string> SaveAsync(CorePeer peer, WorkflowDefinition input, string? before)
    {
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), input, before)).ConfigureAwait(false);
        Assert.True(saved.Activation.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(saved));
        return Assert.IsType<string>(saved.Revision);
    }

    /// <summary>旧参加実体による一方の担当を保存します。</summary>
    /// <returns>分岐した担当版です。</returns>
    private static async Task<string> ForkAsync(IDurableRepository store, SourcePcAssignment assignment, string id)
    {
        PeerInfo owner = assignment.ConfirmedPeers.Single(peer => string.Equals(peer.PeerId, id, StringComparison.Ordinal));
        DurableEntry entry = Assert.IsType<DurableEntry>(await store.ReadAsync(Scope, Node).ConfigureAwait(false));
        SourcePcAssignment branch = assignment with { OperationId = Guid.NewGuid(), Targets = [owner], ConfirmedPeers = [owner] };
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(branch.OperationId, [new(Scope, Node, entry.Version, NodeValue.FromObject(branch))]).ConfigureAwait(false)).Outcome);
        return (await store.ReadAsync(Scope, Node).ConfigureAwait(false))!.Version;
    }
}
