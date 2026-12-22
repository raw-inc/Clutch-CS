using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>確定応答がそろわないまま停止した二つの Core で、再参加から元操作の最終確認までを検証します。</summary>
public sealed class CommitConflictRecoveryProcessTests
{
    private static string Scope => "state:cluster";
    private static string Key => "sample";

    /// <summary>競合の解消が再参加の前でも後でも、固定した全参加者の保存結果を確認できます。</summary>
    /// <returns>実際の同期、管理 API による明示解消、確定通知と保護解除の検証です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejoiningMemberConfirmsItsOriginalCommitAsync(bool resolvedOffline)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, "host-a", 100);
        CorePeer second = new(cluster, "b", port, false, "host-b", 900);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync();
        await second.StartAsync();
        await JoinedAsync(first, second, "ready");
        PeerInfo[] members = (await first.GetAsync<JsonElement>("status")).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        await Task.WhenAll(first.StopAsync(), second.StopAsync());

        IDurableRepository sender = await HistoryRetentionFixture.OpenAsync(first, "a");
        IDurableRepository receiver = await HistoryRetentionFixture.OpenAsync(second, "b");
        IDurableRepository branch = await RepositoryFactory.CreateAsync(Path.Combine(second.DirectoryPath, "branch"), "c", new());
        DurableReceipt original = await SeedConflictAsync(sender, receiver, branch, members);
        Guid id = original.OperationId;
        string key = id.ToString("N");
        string? later = null;
        if (resolvedOffline)
        {
            // 現在版を先にそろえ、再参加時に再び同じ履歴が届くことを前提にしないようにします。
            string[] versions = (await receiver.GetConflictsAsync(Scope)).Select(entry => entry.Version).ToArray();
            DurableReceipt resolved = await receiver.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, null, NodeValue.FromObject(42), versions)]);
            DurableReceipt next = await receiver.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, Assert.Single(resolved.Entries).Version, NodeValue.FromObject(77))]);
            later = Assert.Single(next.Entries).Version;
            Assert.True(await sender.ImportAsync(await receiver.ReadCurrentStateAsync()));
            Assert.Equal(await sender.GetSharedVersionAsync(), await receiver.GetSharedVersionAsync());
        }
        await first.StartAsync();
        Assert.Equal("Replication.CommitDecided", (await ReadDecisionAsync(sender, key)).Reason);
        Assert.Equal(EOutcome.Unknown, (await receiver.ReadReceiptAsync(id))?.Outcome);
        await second.StartAsync();
        if (!resolvedOffline)
        {
            await JoinedAsync(first, second, "degraded");
            Assert.Equal(EOutcome.Unknown, (await ReadDecisionAsync(sender, key)).Outcome);
            Assert.Equal(2, (await receiver.GetConflictsAsync(Scope)).Count);
            Assert.Null(await receiver.ReadAsync("peer:receipt-reconciliation", key));
            ConflictListSummary conflict = Assert.Single((await first.GetAsync<ConflictListPage>("conflicts.list")).Entries);
            Assert.Equal(2, conflict.CandidateVersions.Count);
            Assert.Contains(key, conflict.CandidateVersions);
            ConflictResolveRequest request = new(Guid.NewGuid(), conflict.Id, conflict.CandidateVersions, key);
            Assert.Equal(EOutcome.Succeeded, (await first.PostAsync<ConflictResolveResult>("conflicts.resolve", request)).Shared.Outcome);
        }
        await JoinedAsync(first, second, "ready");
        await HistoryRetentionFixture.WaitForSettlementAsync(sender, receiver, id);
        Assert.Equal(ContractJson.Hash(original), ContractJson.Hash(await ReadDecisionAsync(sender, key)));
        Assert.NotNull(await receiver.ReadAsync("peer:receipt-reconciliation", key));
        foreach (IDurableRepository store in new[] { sender, receiver })
        {
            Assert.Equal(ContractJson.Hash(original), ContractJson.Hash(await store.ReadReceiptAsync(id)));
            Assert.Null(await store.ReadPreparationAsync(id));
            Assert.Empty(await store.GetConflictsAsync(Scope));
            DurableEntry current = (await store.ReadAsync(Scope, Key))!;
            Assert.NotEqual(key, current.Version);
            if (resolvedOffline)
            {
                Assert.Equal(later, current.Version);
                Assert.Equal(77, current.Value!.Json.GetInt32());
            }
            else
            {
                Assert.Contains(key, current.MergedVersions!);
                Assert.Equal(42, current.Value!.Json.GetInt32());
            }
        }
    }

    /// <summary>実際の参加者を固定し、受信側の準備と確定の間に第三の保存先の分岐を取り込みます。</summary>
    /// <returns>複製元だけが確認できた元操作の結果です。</returns>
    private static async Task<DurableReceipt> SeedConflictAsync(IDurableRepository sender, IDurableRepository receiver, IDurableRepository branch, PeerInfo[] members)
    {
        Guid id = Guid.NewGuid();
        string key = id.ToString("N");
        Assert.Equal(EOutcome.Succeeded, (await branch.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, null, NodeValue.FromObject(-1))]).ConfigureAwait(false)).Outcome);
        DurableEntry parent = Assert.Single((await sender.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, null, NodeValue.FromObject(0))]).ConfigureAwait(false)).Entries);
        Assert.True(await receiver.ImportAsync(await sender.ExportAsync().ConfigureAwait(false)).ConfigureAwait(false));
        IReadOnlyList<DurableMutation> changes = await sender.StampAsync([new(Scope, Key, parent.Version, NodeValue.FromObject(42)) { AwaitAcknowledgement = true }]).ConfigureAwait(false);
        DurableReceipt prepared = await sender.PrepareAsync(id, changes).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, prepared.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await receiver.PrepareAsync(id, changes).ConfigureAwait(false)).Outcome);
        Assert.False(await receiver.ImportAsync(await branch.ExportAsync().ConfigureAwait(false)).ConfigureAwait(false));
        DurableReceipt pending = new(id, prepared.Fingerprint, EOutcome.Unknown, [], "Replication.CommitDecided");
        Assert.Equal(EOutcome.Succeeded, (await sender.ApplyBatchAsync(Guid.NewGuid(), [
            new("cluster:operations", key, null, NodeValue.FromObject(pending)),
            new("cluster:replication-members", key, null, NodeValue.FromObject(members)),
        ]).ConfigureAwait(false)).Outcome);
        DurableReceipt confirmed = await sender.CommitAsync(id).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, confirmed.Outcome);
        Assert.Equal("Persistence.CommitConflict", (await receiver.CommitAsync(id).ConfigureAwait(false)).Reason);
        return confirmed;
    }

    /// <summary>参加者ごとの保存結果とは別に、複製元の判断を読み取ります。</summary>
    /// <returns>元操作の複製結果です。</returns>
    private static async Task<DurableReceipt> ReadDecisionAsync(IDurableRepository sender, string key)
        => (await sender.ReadAsync("cluster:operations", key).ConfigureAwait(false))!.Value!.Json.Deserialize<DurableReceipt>()!;

    /// <summary>片方だけが参加した時点で次の操作へ進まないよう、双方の観測を待ちます。</summary>
    /// <returns>双方が同じ参加状態を確認するまでの待機です。</returns>
    private static Task JoinedAsync(CorePeer first, CorePeer second, string status) => CorePeer.WaitAsync(async token =>
    {
        foreach (CorePeer peer in new[] { first, second })
        {
            JsonElement state = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            int count = state.GetProperty("peers").EnumerateArray().Count(item => string.Equals(item.GetProperty("status").GetString(), status, StringComparison.Ordinal));
            if (count != 2)
            {
                return false;
            }
        }
        return true;
    });
}
