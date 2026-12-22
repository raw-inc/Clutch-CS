using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>準備と確定の間に別の版を取り込み、同じ操作に対する成功と結果不明を実際の保存処理で作ります。</summary>
internal sealed class SplitCommit(FailoverCluster cluster, PeerInfo[] participants)
{
    internal const string Scope = "state:cluster";
    internal const string Key = "split";
    private const string Origin = "a";
    private const string Evidence = "e";
    private const string Unresolved = "f";
    internal Guid Operation
    {
        get;
    } = Guid.NewGuid();

    internal string Version => Operation.ToString("N");
    internal DurableReceipt Original
    {
        get; private set;
    } = null!;

    internal string Successor
    {
        get; private set;
    } = string.Empty;

    internal string Fork
    {
        get; private set;
    } = string.Empty;

    /// <summary>実際に合流した実体を固定し、A～D だけが成功を持つ時点を検査します。</summary>
    /// <returns>E は解消済みの後続版、F は並行分岐を残した状態です。</returns>
    internal async Task PrepareAsync(string parent)
    {
        IDurableRepository origin = cluster.Store("a");
        IReadOnlyList<DurableMutation> changes = await origin.StampAsync([new(Scope, Key, parent, NodeValue.FromObject(42)) { AwaitAcknowledgement = true }]).ConfigureAwait(false);
        string? fingerprint = null;
        foreach (PeerInfo peer in participants)
        {
            DurableReceipt prepared = await cluster.Store(peer.PeerId).PrepareAsync(Operation, changes).ConfigureAwait(false);
            Assert.Equal(EOutcome.Succeeded, prepared.Outcome);
            fingerprint ??= prepared.Fingerprint;
            Assert.Equal(fingerprint, prepared.Fingerprint);
        }
        DurableReceipt decision = new(Operation, fingerprint!, EOutcome.Unknown, [], "Replication.CommitDecided");
        DurableReceipt recorded = await origin.ApplyBatchAsync(Guid.NewGuid(), [
            new("cluster:operations", Version, null, NodeValue.FromObject(decision)),
            new("cluster:replication-members", Version, null, NodeValue.FromObject(participants)),
        ]).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, recorded.Outcome);
        cluster.Trace(new { Operation, fingerprint, parent, fixedMembers = participants.Select(peer => new { peer.PeerId, peer.InstanceId }) });

        // E と F で別の分岐を作ります。E の解消で F の並行変更まで解消されてはなりません。
        RepositorySnapshot basis = await origin.ReadCurrentStateAsync().ConfigureAwait(false);
        foreach (string id in new[] { "e", "f" })
        {
            IDurableRepository branch = await RepositoryFactory.CreateAsync(Path.Combine(cluster[id].DirectoryPath, "branch"), "branch-" + id, new()).ConfigureAwait(false);
            Assert.True(await branch.ImportAsync(basis).ConfigureAwait(false));
            int other = -1;
            if (id is Unresolved)
            {
                other = -2;
            }
            DurableReceipt fork = await branch.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, parent, NodeValue.FromObject(other))]).ConfigureAwait(false);
            Assert.Equal(EOutcome.Succeeded, fork.Outcome);
            Assert.True(await cluster.Store(id).ImportAsync(await branch.ReadCurrentStateAsync().ConfigureAwait(false)).ConfigureAwait(false));
            if (id is Unresolved)
            {
                Fork = Assert.Single(fork.Entries).Version;
            }
        }
        foreach (string id in new[] { "a", "b", "c", "d", "e", "f" })
        {
            DurableReceipt actual = await cluster.Store(id).CommitAsync(Operation).ConfigureAwait(false);
            Assert.Equal(fingerprint, actual.Fingerprint);
            Assert.Equal(parent, Assert.Single(actual.Entries).ParentVersion);
            Assert.Equal(Version, Assert.Single(actual.Entries).Version);
            if (id is Origin)
            {
                Original = actual;
                Assert.Equal(EOutcome.Succeeded, Original.Outcome);
            }
            if (id is Evidence or Unresolved)
            {
                Assert.Equal(EOutcome.Unknown, actual.Outcome);
                Assert.Equal("Persistence.CommitConflict", actual.Reason);
                Assert.Equal(2, (await cluster.Store(id).GetConflictsAsync(Scope).ConfigureAwait(false)).Count);
            }
            else
            {
                Assert.Equal(ContractJson.Hash(Original), ContractJson.Hash(actual));
            }
            cluster.Trace(new { peer = id, actual.OperationId, actual.Outcome, actual.Reason });
        }

        IDurableRepository early = cluster.Store("e");
        string[] versions = (await early.GetConflictsAsync(Scope).ConfigureAwait(false)).Select(entry => entry.Version).ToArray();
        DurableReceipt resolution = await early.ResolveConflictAsync(Guid.NewGuid(), Scope, Key, versions, NodeValue.FromObject(77)).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, resolution.Outcome);
        Successor = Assert.Single(resolution.Entries).Version;
        Assert.Contains(Version, resolution.Entries[0].MergedVersions!);
        Assert.Empty(await early.GetConflictsAsync(Scope).ConfigureAwait(false));
        Assert.Equal(EOutcome.Unknown, (await early.ReadReceiptAsync(Operation).ConfigureAwait(false))?.Outcome);
        await AssertUnconfirmedAsync().ConfigureAwait(false);
    }

    /// <summary>参加者の過半数や別の Peer の補完だけでは F の元操作を成功にしません。</summary>
    /// <returns>F の未確定記録と並行分岐、複製元の確定待ちの確認です。</returns>
    internal async Task AssertUnconfirmedAsync()
    {
        await CheckDecisionAsync(EOutcome.Unknown).ConfigureAwait(false);
        IDurableRepository store = cluster.Store("f");
        DurableReceipt receipt = Assert.IsType<DurableReceipt>(await store.ReadReceiptAsync(Operation).ConfigureAwait(false));
        Assert.Equal(EOutcome.Unknown, receipt.Outcome);
        Assert.Equal(Original.Fingerprint, receipt.Fingerprint);
        Assert.Equal("Persistence.CommitConflict", receipt.Reason);
        DurableEntry[] conflicts = (await store.GetConflictsAsync(Scope).ConfigureAwait(false)).Where(entry => entry.Key is Key).ToArray();
        cluster.Trace(new { receipt.OperationId, receipt.Reason, versions = conflicts.Select(entry => new { entry.Version, entry.ParentVersion }) });
        Assert.Contains(conflicts, entry => string.Equals(entry.Version, Fork, StringComparison.Ordinal));
        Assert.Contains(conflicts, entry => string.Equals(entry.Version, Version, StringComparison.Ordinal) || string.Equals(entry.Version, Successor, StringComparison.Ordinal));
        Assert.Null(await store.ReadAsync("peer:receipt-reconciliation", Version).ConfigureAwait(false));
        foreach (string id in new[] { "a", "b", "c", "d" })
        {
            Assert.Equal(ContractJson.Hash(Original), ContractJson.Hash(await cluster.Store(id).ReadReceiptAsync(Operation).ConfigureAwait(false)));
        }
    }

    /// <summary>元操作を再度適用せず、保存した結果と後続版を別々に確認します。</summary>
    /// <returns>必要な全員の確認後に限り、同じ結果になり予約が解放されたことの検査です。</returns>
    internal async Task VerifyAsync(string resolved)
    {
        await cluster.UntilAsync("fixed commit " + Version, async token =>
        {
            DurableEntry? decision = await cluster.Store("a").ReadAsync("cluster:operations", Version, token).ConfigureAwait(false);
            return decision?.Value?.Json.Deserialize<DurableReceipt>()?.Outcome == EOutcome.Succeeded;
        }).ConfigureAwait(false);
        await CheckDecisionAsync(EOutcome.Succeeded).ConfigureAwait(false);
        foreach (PeerInfo peer in participants)
        {
            IDurableRepository store = cluster.Store(peer.PeerId);
            await HistoryRetentionFixture.WaitForSettlementAsync(cluster.Store("a"), store, Operation).ConfigureAwait(false);
            Assert.Equal(ContractJson.Hash(Original), ContractJson.Hash(await store.ReadReceiptAsync(Operation).ConfigureAwait(false)));
            Assert.Null(await store.ReadPreparationAsync(Operation).ConfigureAwait(false));
            Assert.False(await store.HasPendingWriteAsync(Scope, Key).ConfigureAwait(false));
            Assert.Empty(await store.GetConflictsAsync(Scope).ConfigureAwait(false));
            DurableEntry current = (await store.ReadAsync(Scope, Key).ConfigureAwait(false))!;
            Assert.Equal(resolved, current.Version);
            Assert.Equal(77, current.Value!.Json.GetInt32());
            Assert.NotEqual(Version, current.Version);
            cluster.Trace(new { peer.PeerId, current.Version, current.ParentVersion, confirmed = Version });
        }
    }

    /// <summary>後続版の同期と元の操作の確認は別々に進むため、各段階で同じ操作を全員に照会します。</summary>
    /// <returns>保存結果と実体別の累積 I/O、基準点数の記録です。</returns>
    internal async Task RecordAsync(string phase)
    {
        foreach (string id in cluster.Live)
        {
            IDurableRepository store = cluster.Store(id);
            using HistoryArchiveService history = new(store);
            DurableReceipt? receipt = await store.ReadReceiptAsync(Operation).ConfigureAwait(false);
            DurableEntry? current = await store.ReadAsync(Scope, Key).ConfigureAwait(false);
            cluster.Trace(new
            {
                phase, id, instance = cluster.Instance(id), Operation, outcome = receipt?.Outcome, reason = receipt?.Reason,
                version = current?.Version, parent = current?.ParentVersion, merged = current?.MergedVersions,
                checkpoints = (await history.ReadCheckpointsAsync().ConfigureAwait(false)).Count,
                resources = cluster.Sample(id),
            });
        }
    }

    /// <summary>複製先の保存結果を、複製元で全員分の確認を終えた証拠とはみなしません。</summary>
    /// <returns>元の判断、指紋、固定した全実体です。</returns>
    internal async Task CheckDecisionAsync(EOutcome expected)
    {
        IDurableRepository origin = cluster.Store("a");
        DurableEntry decision = (await origin.ReadAsync("cluster:operations", Version).ConfigureAwait(false))!;
        DurableReceipt actual = decision.Value!.Json.Deserialize<DurableReceipt>()!;
        Assert.Equal(expected, actual.Outcome);
        Assert.Equal(Original.Fingerprint, actual.Fingerprint);
        DurableEntry membership = (await origin.ReadAsync("cluster:replication-members", Version).ConfigureAwait(false))!;
        Assert.Equal(ContractJson.Hash(participants), ContractJson.Hash(membership.Value!.Json.Deserialize<PeerInfo[]>()));
    }
}
