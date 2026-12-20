using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>各参加者が確定した後、最後の応答だけを失ったところから二つの実 Core を復旧します。</summary>
public sealed class ReplicationRetentionProcessTests
{
    /// <summary>保守を先に実行した側にかかわらず、元の結果を確認し、後の変更を上書きしません。</summary>
    /// <returns>起動後の自動再照会と確定通知の完了です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryConfirmsOriginalCommitWithoutReapplyingItAsync(bool retireReceiver)
    {
        string id = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(id, "a", port, true, "host-a", 100);
        CorePeer second = new(id, "b", port, false, "host-b", 900);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        await ReadyAsync(first).ConfigureAwait(true);
        await ReadyAsync(second).ConfigureAwait(true);
        PeerInfo[] members = (await first.GetAsync<JsonElement>("status").ConfigureAwait(true)).GetProperty("peers").Deserialize<PeerInfo[]>(ContractJson.Options)!;
        await Task.WhenAll(first.StopAsync(), second.StopAsync()).ConfigureAwait(true);

        IDurableRepository sender = await RepositoryFactory.CreateAsync(Path.Combine(first.DirectoryPath, "state"), "a", new()).ConfigureAwait(true);
        IDurableRepository receiver = await RepositoryFactory.CreateAsync(Path.Combine(second.DirectoryPath, "state"), "b", new()).ConfigureAwait(true);
        Guid original = Guid.NewGuid();
        string key = original.ToString("N");
        string scope = "workflow:recovery";
        IReadOnlyList<DurableMutation> changes = await sender.StampAsync([new(scope, "sample", null, NodeValue.FromObject(42)) { AwaitAcknowledgement = true }]).ConfigureAwait(true);
        DurableReceipt prepared = await sender.PrepareAsync(original, changes).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, prepared.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await receiver.PrepareAsync(original, changes).ConfigureAwait(true)).Outcome);
        DurableReceipt pending = new(original, prepared.Fingerprint, EOutcome.Unknown, [], "Replication.CommitDecided");
        Assert.Equal(EOutcome.Succeeded, (await sender.ApplyBatchAsync(Guid.NewGuid(), [
            new("cluster:operations", key, null, NodeValue.FromObject(pending)),
            new("cluster:replication-members", key, null, NodeValue.FromObject(members)),
        ]).ConfigureAwait(true)).Outcome);
        Guid later = Guid.NewGuid();
        foreach (IDurableRepository store in new[] { sender, receiver })
        {
            Assert.Equal(EOutcome.Succeeded, (await store.CommitAsync(original).ConfigureAwait(true)).Outcome);
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(later, [new(scope, "sample", key, NodeValue.FromObject(77))]).ConfigureAwait(true)).Outcome);
        }
        if (retireReceiver)
        {
            await ScheduleHistoryProcessTests.MaintainAsync(second, "b").ConfigureAwait(true);
        }
        else
        {
            await ScheduleHistoryProcessTests.MaintainAsync(first, "a").ConfigureAwait(true);
        }

        await second.StartAsync().ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await ReadyAsync(second).ConfigureAwait(true);
        await ReadyAsync(first).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
        {
            DurableEntry? entry = await sender.ReadAsync("cluster:operations", key, token).ConfigureAwait(false);
            return entry?.Value?.Json.Deserialize<DurableReceipt>()?.Outcome == EOutcome.Succeeded
                && await sender.ReadAsync("cluster:replication-settlements", key, token).ConfigureAwait(false) is null
                && await receiver.ReadAsync("cluster:replication-holds", key, token).ConfigureAwait(false) is null;
        }).ConfigureAwait(true);
        DurableReceipt confirmed = (await sender.ReadAsync("cluster:operations", key).ConfigureAwait(true))!.Value!.Json.Deserialize<DurableReceipt>()!;
        Assert.Equal(prepared.Fingerprint, confirmed.Fingerprint);
        Assert.Equal(42, Assert.Single(confirmed.Entries).Value!.Json.GetInt32());
        foreach (IDurableRepository store in new[] { sender, receiver })
        {
            DurableEntry current = (await store.ReadAsync(scope, "sample").ConfigureAwait(true))!;
            Assert.Equal(later.ToString("N"), current.Version);
            Assert.Equal(77, current.Value!.Json.GetInt32());
        }
    }

    /// <summary>相手を発見しただけの段階で保存先を閉じないよう、双方の参加を確認します。</summary>
    /// <returns>現在の二つの実体が通常参加していることの確認です。</returns>
    private static Task ReadyAsync(CorePeer peer) => CorePeer.WaitAsync(async token =>
        (await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("peers").EnumerateArray()
            .Count(item => item.GetProperty("status").GetString() is "ready") == 2);
}
