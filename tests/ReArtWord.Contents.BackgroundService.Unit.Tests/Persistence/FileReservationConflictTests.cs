using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>要求の期限削除で参照したファイル予約は、どちらの分岐でも復旧できるように残します。</summary>
public sealed class FileReservationConflictTests
{
    private const string Ledger = "file:reservations";
    private const string Transactions = "file:transactions";
    private const string Receipts = "receipts:p";

    /// <summary>形式の異なる台帳と応答を組み合わせ、保守の前後で現役の候補と復旧用の応答を照合します。</summary>
    /// <returns>無関係な応答だけが削除され、競合を明示的に解消できることを確認します。</returns>
    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, true)]
    public async Task RetiringUnrelatedRequestPreservesBothBranchesAsync(bool slots, bool oversized, bool bounded, bool sameTransaction)
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository local = new(path), remote = new(Path.Combine(files.Root, "remote.db"));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid first = Guid.NewGuid();
        RemoteExecutionRequest a = await ReserveAsync(local, first, now, slots, bounded).ConfigureAwait(true);
        Guid other = sameTransaction ? first
                                     : Guid.NewGuid();
        RemoteExecutionRequest b = await ReserveAsync(remote, other, now, slots, bounded).ConfigureAwait(true);
        RepositorySnapshot incoming = await remote.ExportAsync().ConfigureAwait(true);
        Assert.Null(incoming.HistoryBoundary);
        Assert.False(await local.ImportAsync(incoming).ConfigureAwait(true));
        IReadOnlyList<DurableEntry> before = await local.GetConflictsAsync(string.Empty).ConfigureAwait(true);
        Assert.Equal(slots ? 2
                           : 0, before.Count(entry => entry.Scope is "file:reservations:slots"));
        Assert.Equal(sameTransaction ? 2
                                     : 0, before.Count(entry => entry.Scope is Transactions));
        Assert.Equal(2, before.Count(entry => entry.Scope is Ledger));
        Assert.Equal(2, before.Count(entry => entry.Scope is "state:cluster"));

        Guid pending = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await local.PrepareAsync(pending, [new("state:cluster", "pending", null, NodeValue.FromObject(1))]).ConfigureAwait(true)).Outcome);
        string? fingerprint = await local.ReadPreparationAsync(pending).ConfigureAwait(true);
        Assert.NotNull(fingerprint);
        List<DurableEntry> protectedReceipts = [];
        foreach (RemoteExecutionRequest target in new[] { a, b })
        {
            protectedReceipts.Add(await WriteAsync(local, target.DeliveryId, now, bounded).ConfigureAwait(true));
            using DerivedIdentityScope identity = new(EDerivedIdFormat.Uuid8);
            foreach (string phase in new[] { "capture", "restore", "release" })
            {
                protectedReceipts.Add(await WriteAsync(local, FileStageClient.Identity(target.Id, phase), now, false).ConfigureAwait(true));
            }
        }
        Guid unrelated = bounded ? Guid.CreateVersion7(now)
                                 : Guid.NewGuid();
        DurableEntry expired = await WriteAsync(local, unrelated, now, bounded, oversized).ConfigureAwait(true);
        using HistoryArchiveService history = new(local);
        DataRetentionSettings policy = new(1, 3);
        await history.MaintainAsync(new(), policy, now).ConfigureAwait(true);
        await history.MaintainAsync(new(), policy, now.AddDays(2)).ConfigureAwait(true);
        Assert.NotNull(await local.ReadAsync(expired.Scope, expired.Key).ConfigureAwait(true));
        Assert.Equal(!oversized, Archived(path, expired));
        AssertBranches(before, await local.GetConflictsAsync(string.Empty).ConfigureAwait(true));
        Assert.Null(await local.ReadAsync(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key).ConfigureAwait(true));
        await history.MaintainAsync(new(), policy, now.AddDays(5)).ConfigureAwait(true);
        await history.MaintainAsync(new(), policy, now.AddDays(6)).ConfigureAwait(true);
        SqliteRepository reopened = new(path);
        Assert.Null(await reopened.ReadAsync(expired.Scope, expired.Key).ConfigureAwait(true));
        Assert.Equal(!bounded, await reopened.IsHistoryRetiredAsync(expired.Scope, expired.Key).ConfigureAwait(true));
        AssertBranches(before, await reopened.GetConflictsAsync(string.Empty).ConfigureAwait(true));
        Assert.Equal(fingerprint, await reopened.ReadPreparationAsync(pending).ConfigureAwait(true));
        Assert.True(await reopened.HasPendingWriteAsync("state:cluster", "pending").ConfigureAwait(true));
        foreach (DurableEntry receipt in protectedReceipts)
        {
            Assert.Equal(ContractJson.Hash(receipt), ContractJson.Hash(await reopened.ReadAsync(receipt.Scope, receipt.Key).ConfigureAwait(true)));
        }
        Assert.False(await reopened.ImportAsync(incoming).ConfigureAwait(true));
        AssertBranches(before, await reopened.GetConflictsAsync(string.Empty).ConfigureAwait(true));
        await ResolveAsync(reopened, before).ConfigureAwait(true);
        Assert.True(await reopened.ImportAsync(incoming).ConfigureAwait(true));
        Assert.Empty(await reopened.GetConflictsAsync(string.Empty).ConfigureAwait(true));
        Assert.True(await reopened.HasPendingWriteAsync("state:cluster", "pending").ConfigureAwait(true));
    }

    /// <summary>要求履歴がない場合、同じ期間の保守を行ってもファイルの競合に触れません。</summary>
    /// <returns>通常の操作履歴だけを期限削除した後の候補です。</returns>
    [Fact]
    public async Task RetiringOnlyOperationHistoryPreservesReservationsAsync()
    {
        using MediaTestFiles files = new();
        SqliteRepository local = new(Path.Combine(files.Root, "state.db")), remote = new(Path.Combine(files.Root, "remote.db"));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await ReserveAsync(local, Guid.NewGuid(), now, true, false).ConfigureAwait(true);
        await ReserveAsync(remote, Guid.NewGuid(), now, true, false).ConfigureAwait(true);
        Assert.False(await local.ImportAsync(await remote.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        IReadOnlyList<DurableEntry> before = await local.GetConflictsAsync(string.Empty).ConfigureAwait(true);
        Assert.Equal(6, before.Count);
        using HistoryArchiveService history = new(local);
        int removed = 0;
        foreach (int day in new[] { 0, 2, 5, 6 })
        {
            removed += await history.MaintainAsync(new(), new(1, 3), now.AddDays(day)).ConfigureAwait(true);
        }
        Assert.True(0 < removed);
        AssertBranches(before, await local.GetConflictsAsync(string.Empty).ConfigureAwait(true));
    }

    /// <summary>別々の実体に書込み予約を持たせ、同じ操作 ID のときは取引記録自体も分岐させます。</summary>
    /// <returns>復旧で再照会する実行要求です。</returns>
    private static async Task<RemoteExecutionRequest> ReserveAsync(SqliteRepository store, Guid id, DateTimeOffset now, bool slots, bool bounded, CancellationToken cancellationToken = default)
    {
        PeerInfo peer = new("p", Guid.NewGuid(), "host", "127.0.0.1", 10001, EPeerStatus.Ready, 1, now, now);
        FileLease lease = new(id, peer.PeerId, peer.InstanceId, peer, [peer], [new(peer.PeerId, peer.InstanceId, peer.HostId, "output.txt", true)], ReservationId: Guid.NewGuid());
        Guid receiptId = bounded ? Guid.CreateVersion7(now)
                                 : Guid.Empty;
        RemoteExecutionRequest target = new(Guid.NewGuid(), Guid.NewGuid(), "workflow", "revision", new("write", "file.upsert", NodeSettings.Schema("{}")),
            new Dictionary<string, NodeValue>(), peer.PeerId, peer.InstanceId, now, ReceiptId: receiptId);
        FileTransactionOperation operation = new("request", new(id, [target]), [peer], peer.PeerId, peer.InstanceId, lease,
            new(id, EOutcome.Unknown, []), true) { IdentityFormat = EDerivedIdFormat.Uuid8 };
        FileReservationLedger ledger = await FileReservationLedger.ReadAsync(store, Ledger, cancellationToken).ConfigureAwait(false);
        Guid change = Guid.NewGuid();
        DurableMutation[] mutations = [.. ledger.Changes(change, lease, null, slots),
            new(Transactions, id.ToString("N"), null, FileTransactionRecord.Write(operation)),
            new("state:cluster", "other", null, NodeValue.FromObject(peer.InstanceId))];
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(change, mutations, cancellationToken).ConfigureAwait(false)).Outcome);
        return target;
    }

    /// <summary>圧縮上限を超える場合も本物の応答として保存し、削除経路を切り替えます。</summary>
    /// <returns>保存した応答です。</returns>
    private static async Task<DurableEntry> WriteAsync(SqliteRepository store, Guid id, DateTimeOffset now, bool bounded, bool oversized = false, CancellationToken cancellationToken = default)
    {
        string scope = bounded ? BoundedRequestReceipts.Prefix + Receipts
                               : Receipts;
        DateTimeOffset? savedAt = bounded ? now
                                          : null;

        // 圧縮前の見積もりは、JSON のエスケープを考慮して 1 文字を最大 6 バイトと数えます。
        string text = oversized ? new string('x', HistoryBlockCodec.MaximumBytes / 6 + 1)
                                : "done";
        RequestReceipt receipt = new("request", Guid.NewGuid(), now, new(EOutcome.Succeeded, NodeValue.FromObject(text)), savedAt);
        return Assert.IsType<DurableEntry>(await RequestReceiptPersistence.WriteAsync(store, scope, id.ToString("N"), null, NodeValue.FromObject(receipt), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>どちらの削除経路を通るか、保守直後の索引で確認します。</summary>
    /// <returns>対象の応答が圧縮ブロックに移ったかどうかです。</returns>
    private static bool Archived(string path, DurableEntry entry)
    {
        using SqliteSession session = new(path, write: false);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT 1 FROM history_index WHERE kind='entry' AND key=$key";
        command.Parameters.AddWithValue("$key", DurableRepository.GetAddress(entry.Scope, entry.Key));
        return command.ExecuteScalar() is not null;
    }

    /// <summary>候補の順序に依存せず、キー、版、本文を含めて照合します。</summary>
    private static void AssertBranches(IReadOnlyList<DurableEntry> expected, IReadOnlyList<DurableEntry> actual)
        => Assert.Equal(expected.Select(ContractJson.Hash).Order(StringComparer.Ordinal), actual.Select(ContractJson.Hash).Order(StringComparer.Ordinal));

    /// <summary>確認した全候補の版を指定して、予約と取引をまとめて現在側に確定します。</summary>
    /// <returns>解消の確定結果です。</returns>
    private static async Task ResolveAsync(SqliteRepository store, IReadOnlyList<DurableEntry> before, CancellationToken cancellationToken = default)
    {
        List<DurableMutation> mutations = [];
        foreach (IGrouping<(string Scope, string Key), DurableEntry> group in before.GroupBy(entry => (entry.Scope, entry.Key)))
        {
            DurableEntry? current = await store.ReadAsync(group.Key.Scope, group.Key.Key, cancellationToken).ConfigureAwait(false);
            mutations.Add(new(group.Key.Scope, group.Key.Key, current!.Version, current.Value, group.Select(entry => entry.Version).ToArray()));
        }
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), mutations, cancellationToken).ConfigureAwait(false)).Outcome);
    }
}
