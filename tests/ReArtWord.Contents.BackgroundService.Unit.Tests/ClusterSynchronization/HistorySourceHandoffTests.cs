using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Recovery;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;
using Xunit.Abstractions;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization.StagedSynchronizationTests;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;

/// <summary>実通信を使い、背景取得の開始だけを制御して、元の担当が消える順序を固定します。</summary>
public sealed class HistorySourceHandoffTests(ITestOutputHelper output)
{
    /// <summary>履歴を提供する A が停止し、元の操作には参加していなかった B が補完を引き継ぎます。</summary>
    /// <returns>六つの独立した保存先で、補完元を替えても確定した実体と結果は変わらないことを検査します。</returns>
    [Fact]
    public async Task AnotherHistoryProviderDoesNotReplaceTheOriginalMembersAsync()
    {
        using MediaTestFiles files = new();
        string name = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        string DirectoryFor(string id) => Path.Combine(files.Root, id);
        Task<RepositoryRuntime> OpenAsync(string id) => RepositoryFactory.CreateRuntimeAsync(DirectoryFor(id), id, new());
        using RepositoryRuntime a = await OpenAsync("a"), b = await OpenAsync("b"), c = await OpenAsync("c"),
            d = await OpenAsync("d"), e = await OpenAsync("e"), f = await OpenAsync("f");
        HistoryClock clock = new();
        PeerCluster Member(string id, RepositoryRuntime runtime) => Create(runtime.Repository, DirectoryFor(id), name, id, port, false, clock);
        await using PeerCluster target = Member("e", e);
        using IDisposable timers = clock;
        Guid operation = Guid.NewGuid();
        string key = operation.ToString("N");
        string members;
        DurableReceipt original;
        RecoveryRepository incoming = RecoveryRepository.Create(e.Repository)!;
        await using (PeerCluster source = Create(a.Repository, DirectoryFor("a"), name, "a", port, true, clock))
        {
            await source.StartAsync();

            // B は元の確定には参加しません。後から共有履歴を受け取れるよう、空の時点で参加を済ませます。
            await using (PeerCluster future = Member("b", b))
            {
                await future.StartAsync();
                await WaitAsync(source, 2);
                await WaitAsync(future, 2);
            }
            await WaitAsync(source, 1);
            await using (PeerCluster third = Member("c", c), fourth = Member("d", d), sixth = Member("f", f))
            {
                await third.StartAsync();
                await fourth.StartAsync();
                await sixth.StartAsync();
                using CancellationTokenSource selection = new(TimeSpan.FromSeconds(40));
                PeerInfo[] fixedPeers = await ReplicationParticipants.WaitAsync([source, third, fourth, sixth], requireCoordinator: true, cancellationToken: selection.Token);
                original = await source.ReplicateFixedAsync(operation, [new("state:cluster", "cue", null, NodeValue.FromObject(42))], fixedPeers);
                Assert.Equal(EOutcome.Succeeded, original.Outcome);
                members = await MembersAsync(a.Repository, key);
                Assert.Equal(ContractJson.Hash(fixedPeers), members);
                output.WriteLine("operation={0} members={1} fingerprint={2}", operation, members, original.Fingerprint);
                foreach (IDurableRepository store in new[] { c.Repository, d.Repository, f.Repository })
                {
                    Assert.Equal(ContractJson.Hash(original), ContractJson.Hash(await store.ReadReceiptAsync(operation)));
                }
            }
            await WaitAsync(source, 1);
            for (int index = 0; index < 128; index++)
            {
                await a.Repository.AbortPreparedAsync(Guid.NewGuid());
            }
            Assert.True(await b.Repository.ImportAsync(await a.Repository.ExportAsync()));
            RecoveryRepository outgoing = RecoveryRepository.Create(a.Repository)!;
            int deferred = (await outgoing.ReadAsync("a", clock.GetUtcNow())).DeferredHistory!.Count;
            output.WriteLine("source=a deferred={0}", deferred);
            Assert.True(0 < deferred);
            await target.StartAsync();

            // Ready の通知と履歴の取得元は別の記録です。E が A の履歴を未取得として保存する前には A を止めません。
            await WaitAsync(target, 2, incoming);
            Assert.Equal("a", target.CoordinatorId);
            Assert.Equal("a", (await incoming.PendingAsync()).Peer);
            Assert.True(0 < (await incoming.StatusAsync()).Pending);
            Assert.Equal(42, (await e.Repository.ReadAsync("state:cluster", "cue"))!.Value!.Json.GetInt32());
            output.WriteLine("source=a pending={0} receiver={1}", (await incoming.StatusAsync()).Pending, target.LocalInstanceId);
        }
        await WaitAsync(target, 1);
        Assert.Equal("e", target.CoordinatorId);
        clock.Resume();

        // A がいない区間を実際に通過してから、A とは別の提供元 B を参加させます。
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
        while (target.HistorySynchronization?.Problem is null)
        {
            await Task.Delay(20, timeout.Token);
        }
        Assert.True(0 < (await incoming.StatusAsync()).Pending);
        await using PeerCluster alternative = Member("b", b);
        await alternative.StartAsync(timeout.Token);
        await WaitAsync(target, 2);
        while (0 < (await incoming.StatusAsync(timeout.Token)).Pending)
        {
            Assert.Equal(EPeerStatus.Ready, target.GetPeers().Single(peer => peer.InstanceId == target.LocalInstanceId).Status);
            await Task.Delay(100, timeout.Token);
        }
        output.WriteLine("source=b pending=0 owner={0} instance={1}", target.CoordinatorId, alternative.LocalInstanceId);
        Assert.Equal(ContractJson.Hash(original), ContractJson.Hash(await e.Repository.ReadReceiptAsync(operation)));
        Assert.Equal(members, await MembersAsync(a.Repository, key));
        foreach (IDurableRepository store in new[] { a.Repository, b.Repository, c.Repository, d.Repository, e.Repository, f.Repository })
        {
            Assert.Null(await store.ReadPreparationAsync(operation));
            Assert.False(await store.HasPendingWriteAsync("state:cluster", "cue"));
            Assert.Equal(key, (await store.ReadAsync("state:cluster", "cue"))!.Version);
        }
    }

    /// <summary>新しい取得元が元の保存操作の確認対象に入っていないことを照合します。</summary>
    /// <returns>元の参加者記録全体の指紋です。</returns>
    private static async Task<string> MembersAsync(IDurableRepository store, string key)
    {
        DurableEntry? entry = await store.ReadAsync("cluster:replication-members", key).ConfigureAwait(false);
        return ContractJson.Hash(entry!.Value!.Json.Deserialize<PeerInfo[]>());
    }

    /// <summary>段階同期の試験と同じ確認期限内に、実際の参加者数と担当の選出を確認します。</summary>
    /// <returns>生存通知の時点と Ready の時点を区別した参加確認です。</returns>
    private static async Task WaitAsync(PeerCluster peer, int count, RecoveryRepository? incoming = null)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
        while (peer.GetPeers().Count(item => item.Status == EPeerStatus.Ready) != count || peer.CoordinatorId is null
            || incoming is not null && (await incoming.StatusAsync(timeout.Token).ConfigureAwait(false)).Pending == 0)
        {
            await Task.Delay(20, timeout.Token).ConfigureAwait(false);
        }
    }
}
