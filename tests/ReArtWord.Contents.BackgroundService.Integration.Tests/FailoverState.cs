using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence.InternalData;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>管理要求と、その結果として保存された共有変更の ID を分けて追跡します。</summary>
internal sealed record FailoverState(InternalDataTarget Target, string Version, int Value, Guid[] Participants, string Fingerprint)
{
    /// <summary>実行中の Core に書き込み、離脱前にその時点の各参加者の確定結果を照合します。</summary>
    /// <returns>新しい参加者に置き換えずに再照会するための元操作の記録です。</returns>
    internal static async Task<FailoverState> WriteAsync(FailoverCluster cluster, string origin, string key, int value, string? parent = null)
    {
        InternalDataTarget target = new(string.Empty, EInternalDataScope.Cluster, key);
        InternalDataWriteRequest request = new(Guid.NewGuid(), target, parent, NodeValue.FromObject(value));
        InternalDataWriteResult saved = await cluster[origin].PostAsync<InternalDataWriteResult>("internal-data.write", request).ConfigureAwait(false);
        Assert.Equal(request.OperationId, saved.OperationId);
        Assert.True(saved.Result.Applied, JsonSerializer.Serialize(saved));
        Assert.Equal(EOutcome.Succeeded, saved.Result.PersistenceOutcome);
        string version = saved.Result.Current!.Revision!;
        Guid id = Guid.Parse(version);

        // 共有 State の比較更新は、要求を受けた Peer から Coordinator へ転送されます。
        string coordinator = (await cluster[origin].GetAsync<JsonElement>("status").ConfigureAwait(false)).GetProperty("coordinator").GetString()!;
        IDurableRepository store = cluster.Store(coordinator);
        DurableReceipt receipt = Assert.IsType<DurableReceipt>(await store.ReadReceiptAsync(id).ConfigureAwait(false));
        Assert.Equal(parent, Assert.Single(receipt.Entries).ParentVersion);
        DurableEntry? membership = await store.ReadAsync("cluster:replication-members", id.ToString("N")).ConfigureAwait(false);
        Assert.NotNull(membership);
        PeerInfo[] confirmed = membership.Value!.Json.Deserialize<PeerInfo[]>()!;
        cluster.Trace(new { origin, coordinator, key, request.OperationId, version, receipt.Fingerprint, members = confirmed.Select(member => new { member.PeerId, member.InstanceId }) });
        Assert.Equal(cluster.Live.Select(cluster.Instance).Order(), confirmed.Select(member => member.InstanceId).Order());
        foreach (string peer in cluster.Live)
        {
            await HistoryRetentionFixture.WaitForSettlementAsync(store, cluster.Store(peer), id).ConfigureAwait(false);
        }
        FailoverState result = new(target, version, value, confirmed.Select(member => member.InstanceId).ToArray(), receipt.Fingerprint);
        await result.CheckAsync(cluster).ConfigureAwait(false);
        return result;
    }

    /// <summary>向きの違う同期や再起動で、確定済みの値・版と元の完了記録が変わっていないことを確認します。</summary>
    /// <returns>参加している各 Peer への直接照会です。</returns>
    internal async Task CheckAsync(FailoverCluster cluster)
    {
        Guid id = Guid.Parse(Version);
        foreach (string peer in cluster.Live)
        {
            InternalDataReadResult current = await cluster[peer].GetAsync<InternalDataReadResult>("internal-data.read", Target).ConfigureAwait(false);
            Assert.True(current.ConfirmedKnown);
            Assert.Equal(Version, current.ConfirmedRevision);
            Assert.Equal(Value, current.ConfirmedValue!.Json.GetInt32());
            IDurableRepository store = cluster.Store(peer);
            Assert.False(await store.HasPendingWriteAsync("state:cluster", Target.Key).ConfigureAwait(false));
            DurableReceipt receipt = Assert.IsType<DurableReceipt>(await store.ReadReceiptAsync(id).ConfigureAwait(false));
            Assert.Equal(Fingerprint, receipt.Fingerprint);
            Assert.Equal(EOutcome.Succeeded, receipt.Outcome);
            Assert.Equal(Version, Assert.Single(receipt.Entries).Version);
            DurableEntry? saved = await store.ReadAsync("cluster:replication-members", id.ToString("N")).ConfigureAwait(false);
            if (saved is not null)
            {
                Assert.Equal(Participants.Order(), saved.Value!.Json.Deserialize<PeerInfo[]>()!.Select(item => item.InstanceId).Order());
            }
        }
    }

    /// <summary>同じ内容を再同期した後、無変更の保守で基準点を再作成しないことを確認します。</summary>
    /// <returns>一巡目の基準点を特定してから、次の二巡で同じ ID を確認します。</returns>
    internal static async Task CheckMaintenanceAsync(FailoverCluster cluster)
    {
        DataRetentionSettings policy = new(CheckpointEvents: 1);
        foreach (string id in cluster.Live)
        {
            IDurableRepository store = cluster.Store(id);
            Assert.Empty(await store.GetConflictsAsync("state:cluster").ConfigureAwait(false));
            Assert.Empty((await store.ReadCurrentStateAsync().ConfigureAwait(false)).PendingOperations ?? []);
            using HistoryArchiveService archive = new(store);
            await archive.MaintainAsync(new(), policy, DateTimeOffset.UtcNow).ConfigureAwait(false);
            string[] original = (await archive.ReadCheckpointsAsync().ConfigureAwait(false)).Select(point => point.Id).ToArray();
            Assert.NotEmpty(original);
            cluster.Trace(new { peer = id, checkpoints = original });
            IDurableRepository source = cluster.Store(cluster.Live.First(other => !string.Equals(id, other, StringComparison.Ordinal)));
            for (int pass = 0; pass < 2; pass++)
            {
                Assert.True(await store.ImportAsync(await source.ReadCurrentStateAsync().ConfigureAwait(false)).ConfigureAwait(false));
                await archive.MaintainAsync(new(), policy, DateTimeOffset.UtcNow).ConfigureAwait(false);
                Assert.Equal(original, (await archive.ReadCheckpointsAsync().ConfigureAwait(false)).Select(point => point.Id));
            }
        }
    }
}
