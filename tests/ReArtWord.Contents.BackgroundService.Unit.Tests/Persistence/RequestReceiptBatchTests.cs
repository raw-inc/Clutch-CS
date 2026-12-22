using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>受付の合流でも個別CAS、耐久確認、取消と失敗の境界を維持します。</summary>
public sealed class RequestReceiptBatchTests
{
    /// <summary>同一の追加文を使う一括保存でも、旧形式と期限付きの記録を区別し、圧縮済みの版も照合します。</summary>
    /// <returns>同一キーの再送、保存先の再作成、圧縮前後の版と内容の確認です。</returns>
    [Fact]
    public async Task MixedReceiptScopesRemainDistinctAcrossArchivingAndReopenAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string key = Guid.CreateVersion7(now).ToString("N");
        RequestReceipt complete = new("first", Guid.NewGuid(), now, new(EOutcome.Succeeded, NodeValue.FromObject(1)));
        ReceiptWrite legacy = new("receipts:p", key, null, NodeValue.FromObject(complete));
        ReceiptWrite bounded = new(BoundedRequestReceipts.Prefix + legacy.Scope, key, null, NodeValue.FromObject(complete with { Fingerprint = "second", SavedAt = now }));
        IReadOnlyList<DurableEntry?> saved = store.CompareExchangeReceipts([legacy, bounded, legacy, bounded]);
        Assert.NotNull(saved[0]);
        Assert.NotNull(saved[1]);
        Assert.Null(saved[2]);
        Assert.Null(saved[3]);
        using HistoryArchiveService history = new(store);
        await history.MaintainAsync(new(), new(1, 30), now.AddDays(3));
        Assert.Equal(2, (await history.ReadStatusAsync()).ArchivedRecords);
        SqliteRepository reopened = new(path);
        Assert.Equal(ContractJson.Hash(legacy.Value), ContractJson.Hash((await reopened.ReadAsync(legacy.Scope, key))!.Value));
        Assert.Equal(ContractJson.Hash(bounded.Value), ContractJson.Hash((await reopened.ReadAsync(bounded.Scope, key))!.Value));
        ReceiptWrite update = bounded with { ExpectedVersion = saved[1]!.Version, Value = NodeValue.FromObject(complete with { SavedAt = now }) };
        IReadOnlyList<DurableEntry?> next = reopened.CompareExchangeReceipts([legacy, bounded, update, update]);
        Assert.Null(next[0]);
        Assert.Null(next[1]);
        Assert.NotNull(next[2]);
        Assert.Null(next[3]);
        Assert.Equal(ContractJson.Hash(update.Value), ContractJson.Hash((await reopened.ReadAsync(bounded.Scope, key))!.Value));
        Assert.Equal(ContractJson.Hash(legacy.Value), ContractJson.Hash((await reopened.ReadAsync(legacy.Scope, key))!.Value));
    }

    /// <summary>予約中や削除済みのキーは再作成せず、同じ取引の別の新規要求は保存します。</summary>
    /// <returns>事前の受付条件と、準備済みの操作の確定結果です。</returns>
    [Fact]
    public async Task NewReceiptInsertsHonorReservationsAndRetiredKeysAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        string scope = "receipts:p";
        ReceiptWrite pending = new(scope, Guid.NewGuid().ToString("N"), null, NodeValue.FromObject(1));
        ReceiptWrite retired = pending with { Key = Guid.NewGuid().ToString("N") };
        ReceiptWrite allowed = pending with { Key = Guid.NewGuid().ToString("N") };
        Guid operation = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await store.PrepareAsync(operation, [new(scope, pending.Key, null, NodeValue.FromObject(2))])).Outcome);
        using (SqliteSession session = new(path))
        using (SqliteCommand command = session.HistoryCommand())
        {
            command.CommandText = "INSERT INTO retired_keys(scope,key) VALUES($scope,$key)";
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$key", retired.Key);
            await command.ExecuteNonQueryAsync();
            session.Commit();
        }
        IReadOnlyList<DurableEntry?> saved = store.CompareExchangeReceipts([pending, retired, allowed]);
        Assert.Null(saved[0]);
        Assert.Null(saved[1]);
        Assert.NotNull(saved[2]);
        Assert.Null(await store.ReadAsync(scope, retired.Key));
        Assert.True(await store.HasPendingWriteAsync(scope, pending.Key));
        Assert.Equal(EOutcome.Succeeded, (await store.CommitAsync(operation)).Outcome);
        Assert.Equal(2, (await store.ReadAsync(scope, pending.Key))!.Value!.Json.GetInt32());
    }

    /// <summary>後の行を追加できない場合、先行する行と履歴の分類予約を両方取り消します。</summary>
    [Fact]
    public void FailedReceiptBatchRollsBackRowsAndHistoryCandidates()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_second BEFORE INSERT ON records WHEN NEW.scope='receipts:second'
            BEGIN SELECT RAISE(ABORT,'test receipt rejection'); END
            """;
        command.ExecuteNonQuery();
        ReceiptWrite first = new("receipts:first", Guid.NewGuid().ToString("N"), null, NodeValue.FromObject(1));
        ReceiptWrite second = first with { Scope = "receipts:second" };
        SqliteException failure = Assert.Throws<SqliteException>(() => store.CompareExchangeReceipts([first, second]));
        Assert.Contains("test receipt rejection", failure.Message, StringComparison.Ordinal);
        command.CommandText = "SELECT (SELECT count(*) FROM records WHERE scope='receipts:first')+(SELECT count(*) FROM history_candidates WHERE key=$key)";
        command.Parameters.AddWithValue("$key", DurableRepository.GetAddress(first.Scope, first.Key));
        Assert.Equal(0L, command.ExecuteScalar());
    }

    /// <summary>保存枠の待機中に到着した独立した受付を一度で保存し、確定前には誰も成功しません。</summary>
    /// <returns>再読込みできる個別結果と、一取引内の重複キー拒否です。</returns>
    [Fact]
    public async Task ConcurrentReceiptsWaitForCommitAndKeepIndividualComparisons()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "receipts.db");
        SqliteRepository repository = new(path);
        RequestReceiptBatch batch = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int transactions = 0;
        async ValueTask<IReadOnlyList<DurableEntry?>> Apply(Func<IReadOnlyList<ReceiptWrite>> take, CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref transactions);
            return repository.CompareExchangeReceipts(take(), token);
        }
        string duplicate = Guid.NewGuid().ToString("N");
        List<Task<DurableEntry?>> requests = [batch.WriteAsync(new("receipts:p", duplicate, null, NodeValue.FromObject(1)), Apply).AsTask()];
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            requests.Add(batch.WriteAsync(new("receipts:p", duplicate, null, NodeValue.FromObject(2)), Apply).AsTask());
            for (int index = 0; index < 62; index++)
            {
                requests.Add(batch.WriteAsync(new("receipts:p", Guid.NewGuid().ToString("N"), null, NodeValue.FromObject(index)), Apply).AsTask());
            }
            Assert.All(requests, request => Assert.False(request.IsCompleted));
            Assert.Empty(await repository.ListAsync("receipts:p"));
            release.TrySetResult();
            DurableEntry?[] saved = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, transactions);
            Assert.NotNull(saved[0]);
            Assert.Null(saved[1]);
            Assert.Equal(63, saved.OfType<DurableEntry>().Count());
            SqliteRepository reopened = new(path);
            Assert.Equal(63, (await reopened.ListAsync("receipts:p")).Count);
            Assert.Equal(1, (await reopened.ReadAsync("receipts:p", duplicate))!.Value!.Json.GetInt32());
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(requests).ConfigureAwait(true);
        }
    }

    /// <summary>保存枠の取得失敗で待機者を残さず、取消した一件は次の取引へ混ぜません。</summary>
    /// <returns>全待機者への失敗通知と次回受付の正常終了です。</returns>
    [Fact]
    public async Task FailedAdmissionReleasesEveryWaiterAndCancelledReceiptIsNotWritten()
    {
        RequestReceiptBatch batch = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<IReadOnlyList<DurableEntry?>> Fail(Func<IReadOnlyList<ReceiptWrite>> take, CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            throw new IOException("fixture storage unavailable before taking batch");
        }
        ReceiptWrite first = new("receipts:p", Guid.NewGuid().ToString("N"), null, NodeValue.FromObject(1));
        Task<DurableEntry?> owner = batch.WriteAsync(first, Fail).AsTask();
        List<Task<DurableEntry?>> requests = [owner];
        using CancellationTokenSource cancellation = new();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<DurableEntry?> other = batch.WriteAsync(first with { Key = Guid.NewGuid().ToString("N") }, Fail).AsTask();
            requests.Add(other);
            Task<DurableEntry?> cancelled = batch.WriteAsync(first with { Key = Guid.NewGuid().ToString("N") }, Fail, cancellation.Token).AsTask();
            requests.Add(cancelled);
            await cancellation.CancelAsync();
            release.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => owner.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<IOException>(() => other.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            ValueTask<IReadOnlyList<DurableEntry?>> Save(Func<IReadOnlyList<ReceiptWrite>> take, CancellationToken token)
            {
                ReceiptWrite only = Assert.Single(take());
                return ValueTask.FromResult<IReadOnlyList<DurableEntry?>>([new(only.Scope, only.Key, "confirmed", only.Value)]);
            }
            Assert.NotNull(await batch.WriteAsync(first, Save));
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync().ConfigureAwait(true);
            try
            {
                await Task.WhenAll(requests).ConfigureAwait(true);
            }
            catch (IOException)
            {
                // この試験で保存失敗を返す待機も、全件の終了まで確認します。
            }
        }
    }
}
