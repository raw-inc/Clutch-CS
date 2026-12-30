using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>基準点の読取りと保存の間に実際の実行記録や取込みを挟み、各取引の境界を確認します。</summary>
public sealed class CheckpointConcurrencyTests
{
    private const string Scope = "state:cluster";

    /// <summary>基準点の読取りを閉じる前に、もう一台から届いたノード実行の結果を永続化できます。</summary>
    /// <returns>同一要求の再送でも、保存先に残る結果と実処理が一件ずつであることを確認します。</returns>
    [Fact]
    public async Task RemoteReceiptCommitsWhileTheCheckpointReaderIsOpenAsync()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true, storageParent: WalParent());
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true);
        await fixture.StartAsync("b");
        PeerCluster first = fixture.Peers["a"], second = fixture.Peers["b"];
        PeerInfo[] members = await ManualSafetyFixture.WaitForPairAsync(first, second);
        RoutedRepository target = Assert.IsType<RoutedRepository>(fixture.Repositories["b"]);
        string path = target.HistoryStore!.HistoryPath;
        AssertJournal(path, "wal");
        DurableReceipt savedInput = await first.ReplicateFixedAsync(Guid.NewGuid(), [new(Scope, "value", null, NodeValue.FromObject(1))], members);
        Assert.True(savedInput.Outcome == EOutcome.Succeeded, savedInput.ToString());
        await fixture.AssertSharedSaveAsync("a", savedInput.OperationId);
        int effects = 0;
        second.RemoteExecutionHandler = (_, _) =>
        {
            Interlocked.Increment(ref effects);
            return Task.FromResult(NodeResult.Success(NodeValue.FromObject(42)));
        };

        RequestAdmission admission = RequestAdmission.Start(TimeProvider.System, TimeSpan.FromMinutes(5));
        Guid receiptId = Guid.CreateVersion7(admission.SourceNow);
        RemoteExecutionRequest request = new(OperationIdentity.CreateExecution(), Guid.NewGuid(), "fixture", "revision", new("node", "test", NodeSettings.Schema("{}")),
            new Dictionary<string, NodeValue>(), "b", second.LocalInstanceId, admission.ExpiresAt, BufferedReceipt: true, ReceiptId: receiptId) { Admission = admission };
        SqliteHistoryCheckpoints.Prepared prepared;
        using (SqliteSession reader = await target.HistoryAccessAsync(() => new SqliteSession(path, write: false)))
        {
            Assert.Equal(EOutcome.Succeeded, (await first.ExecuteAsync(request, CancellationToken.None)).Outcome);
            await ManualSafetyFixture.WaitAsync(() => JsonSerializer.SerializeToElement(second.RuntimeStatistics).GetProperty("pending").GetInt32() == 0);
            ClusterRequest delivery = new(receiptId, "node.execute", "b", second.LocalInstanceId, request.ExpiresAt, NodeValue.FromObject(request));
            DurableEntry saved = Assert.IsType<DurableEntry>(await BoundedRequestReceipts.ReadAsync(target, "receipts:b", receiptId, CancellationToken.None));
            Assert.Equal(ContractJson.Hash(delivery), saved.Value!.Json.Deserialize<RequestReceipt>()!.Fingerprint);
            Assert.Equal(EOutcome.Succeeded, (await first.ExecuteAsync(request, CancellationToken.None)).Outcome);
            Assert.Equal(1, effects);
            prepared = Assert.IsType<SqliteHistoryCheckpoints.Prepared>(SqliteHistoryCheckpoints.Prepare(reader, new(), DateTimeOffset.UtcNow));
        }
        Assert.True(await target.HistoryAccessAsync(() => SqliteHistoryCheckpoints.Publish(path, prepared)));
        RepositorySnapshot checkpoint = ReadLatest(path);
        Assert.DoesNotContain(checkpoint.Entries, entry => string.Equals(entry.Key, receiptId.ToString("N"), StringComparison.Ordinal));
        Assert.Contains(checkpoint.Entries, entry => string.Equals(entry.Scope, Scope, StringComparison.Ordinal));
        Assert.Equal(1, effects);
    }

    /// <summary>ローカル履歴しかなければ本文の準備を省き、確定履歴のない取込みでも共有値があれば初回の基準点を作ります。</summary>
    /// <returns>変更のない周期に同じ基準点を追加しないことも確認します。</returns>
    [Fact]
    public async Task InitialCheckpointRequiresSharedContentButNotLocalEventsAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await store.WriteLocalSnapshotAsync("peer:p:test", "local", NodeValue.FromObject(1));
        using (SqliteSession reader = new(path, write: false))
        {
            Assert.Null(SqliteHistoryCheckpoints.Plan(reader, new(), now));
        }
        DurableEntry value = new(Scope, "incoming", Guid.NewGuid().ToString("N"), NodeValue.FromObject(42));
        Assert.True(await store.ImportAsync(new RepositorySnapshot([value], [])));
        using HistoryArchiveService archive = new(store);
        await archive.MaintainAsync(new(), new(), now);
        Assert.Equal(0, Assert.Single(await archive.ReadCheckpointsAsync()).Sequence);
        Assert.Equal(value.Version, Assert.Single(ReadLatest(path).Entries).Version);
        using SqliteSession idle = new(path, write: false);
        Assert.Null(SqliteHistoryCheckpoints.Plan(idle, new(), now.AddDays(10)));
    }

    /// <summary>後から確定した通常の変更は、読取り中の基準点に混ぜず次回の確定件数に残します。</summary>
    /// <returns>読取り開始後の更新と、保存直前の更新の両方で、本文とイベント順序を照合します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotDoesNotCountLaterCommitsAsync(bool duringRead)
    {
        using MediaTestFiles files = new(storageParent: duringRead ? WalParent()
                                                                   : null);
        string path = Path.Combine(files.Root, "state.db");
        using RepositoryRuntime runtime = await RepositoryFactory.CreateRuntimeAsync(files.Root, "p", new());
        RoutedRepository store = Assert.IsType<RoutedRepository>(runtime.Repository);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DataRetentionSettings policy = new(CheckpointEvents: 1);
        string current = await SaveAsync(store, null, 1);
        SqliteHistoryCheckpoints.Prepared prepared;
        using (SqliteSession reader = await store.HistoryAccessAsync(() => new SqliteSession(path, write: false)))
        {
            if (duringRead)
            {
                AssertJournal(path, "wal");
                _ = await SaveAsync(store, current, 2);
            }
            prepared = Assert.IsType<SqliteHistoryCheckpoints.Prepared>(SqliteHistoryCheckpoints.Prepare(reader, policy, now));
        }
        if (!duringRead)
        {
            _ = await SaveAsync(store, current, 2);
        }
        Assert.True(SqliteHistoryCheckpoints.Publish(path, prepared));
        Assert.Equal(1, Assert.Single(SqliteHistoryCheckpoints.List(path)).Sequence);
        Assert.Equal(1, Assert.Single(ReadLatest(path).Entries).Value!.Json.GetInt32());
        using HistoryArchiveService archive = new(store);
        await archive.MaintainAsync(new(), policy, now);
        Assert.Equal(new long[] { 2, 1 }, SqliteHistoryCheckpoints.List(path).Select(item => item.Sequence));
        Assert.Equal(2, Assert.Single(ReadLatest(path).Entries).Value!.Json.GetInt32());
        Assert.False(SqliteHistoryCheckpoints.Publish(path, prepared));
    }

    /// <summary>WAL を使わない場合も、基準点の読取りが終われば後続の書き込みを確定できます。</summary>
    /// <returns>今回の基準点と次回に持ち越した変更の照合です。</returns>
    [Fact]
    public async Task RollbackJournalWriterCommitsAfterCheckpointReadAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        string current = await SaveAsync(store, null, 1);
        AssertJournal(path, "delete");
        DataRetentionSettings policy = new(CheckpointEvents: 1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SqliteHistoryCheckpoints.Prepared prepared;
        using (SqliteSession reader = new(path, write: false))
        using (SqliteSession writer = new(path))
        {
            Guid operation = Guid.NewGuid();
            DurableMutation[] changes = [new(Scope, "number", current, NodeValue.FromObject(2))];
            RepositoryDocument document = writer.Load(operation, changes);
            Assert.Equal(EOutcome.Succeeded, DurableRepository.Apply(document, operation, changes, RepositoryCausality.Fingerprint(changes)).Outcome);
            writer.Save(document);

            // Prepare が読取り取引を解放するため、reader の破棄を待たずに確定できます。
            prepared = Assert.IsType<SqliteHistoryCheckpoints.Prepared>(SqliteHistoryCheckpoints.Prepare(reader, policy, now));
            writer.Commit();
        }
        Assert.True(SqliteHistoryCheckpoints.Publish(path, prepared));
        Assert.Equal(1, Assert.Single(ReadLatest(path).Entries).Value!.Json.GetInt32());
        Assert.True(SqliteHistoryCheckpoints.Capture(path, policy, now));
        Assert.Equal(2, Assert.Single(ReadLatest(path).Entries).Value!.Json.GetInt32());
    }

    /// <summary>未処理の要求がある間に別の取込みが完了した場合も、後の要求を消しません。</summary>
    /// <returns>旧版の固定版を含め、取込みの都度新しい版で確認できることを検証します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportDuringCaptureCannotLoseTheNextRequestAsync(bool requested, bool legacy)
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        using RepositoryRuntime runtime = await RepositoryFactory.CreateRuntimeAsync(files.Root, "p", new());
        IDurableRepository store = runtime.Repository;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        _ = await SaveAsync(store, null, 1);
        if (requested)
        {
            await ImportAsync(store, files.Root, "first", now);
            if (legacy)
            {
                using SqliteSession session = new(path);
                NodeValue required = NodeValue.FromObject(true);
                RepositoryDocument previous = new();
                previous.Entries[DurableRepository.GetAddress(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key)] =
                    new(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key, ContractJson.Hash(required), required);
                session.Save(previous);
                session.Commit();
            }
        }
        SqliteHistoryCheckpoints.Prepared prepared = Prepare(path, now);
        Assert.Equal(requested, prepared.Request is not null);
        await ImportAsync(store, files.Root, "second", now);
        DurableEntry next = (await store.ReadAsync(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key))!;
        Assert.NotEqual(prepared.Request, next.Version);
        Assert.False(SqliteHistoryCheckpoints.Publish(path, prepared));
        Assert.Empty(SqliteHistoryCheckpoints.List(path));
        Assert.True((await store.ReadAsync(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key))!.Value!.Json.GetBoolean());
        using HistoryArchiveService archive = new(store);
        await archive.MaintainAsync(new(), new(), now);
        Assert.False((await store.ReadAsync(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key))!.Value!.Json.GetBoolean());
        RepositorySnapshot checkpoint = ReadLatest(path);
        Assert.NotNull(checkpoint.HistoryBoundary);
        Assert.Contains(checkpoint.Entries, entry => entry.Key is "second");
        Assert.Equal(requested, checkpoint.Entries.Any(entry => entry.Key is "first"));
        await archive.MaintainAsync(new(), new(), now);
        Assert.Single(SqliteHistoryCheckpoints.List(path));
    }

    /// <summary>作成を取り消した場合も、別の保守が先に保存した場合も、基準点を二重に追加しません。</summary>
    /// <returns>別 DB での誤った確定も防ぎます。</returns>
    [Fact]
    public async Task ConcurrentMaintenanceAndCancellationDoNotPublishAnotherCheckpointAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db"), other = Path.Combine(files.Root, "other.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SqliteRepository store = new(path);
        _ = await SaveAsync(store, null, 1);
        _ = await SaveAsync(new SqliteRepository(other), null, 2);
        SqliteHistoryCheckpoints.Prepared prepared = Prepare(path, now);
        Assert.False(SqliteHistoryCheckpoints.Publish(other, prepared));
        Assert.Empty(SqliteHistoryCheckpoints.List(other));
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        Assert.Throws<OperationCanceledException>(() => SqliteHistoryCheckpoints.Publish(path, prepared, cancelled.Token));
        Assert.Empty(SqliteHistoryCheckpoints.List(path));
        Assert.True(SqliteHistoryCheckpoints.Capture(path, new(), now));
        Assert.False(SqliteHistoryCheckpoints.Publish(path, prepared));
        Assert.Single(SqliteHistoryCheckpoints.List(path));
    }

    /// <summary>圧縮中に別の保守が確定した削除や圧縮を巻き戻しません。</summary>
    /// <returns>最新二世代を保護し、未変更の基準点だけを一度圧縮します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompressionDoesNotRestoreExpiredOrAlreadyCompressedRowsAsync(bool delete)
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository store = new(path);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DataRetentionSettings policy = new(1, 3, CheckpointEvents: 1);
        string? version = null;
        for (int index = 0; index < 2; index++)
        {
            version = await SaveAsync(store, version, index);
            Assert.True(SqliteHistoryCheckpoints.Capture(path, policy, now.AddDays(-10)));
        }
        string id = Assert.IsType<string>(SqliteHistoryCheckpoints.Retain(path, policy, now));
        SqliteHistoryCheckpoints.Compressed prepared = Assert.IsType<SqliteHistoryCheckpoints.Compressed>(SqliteHistoryCheckpoints.Compress(path, id));
        if (delete)
        {
            _ = await SaveAsync(store, version, 2);
            Assert.True(SqliteHistoryCheckpoints.Capture(path, policy, now));
            _ = SqliteHistoryCheckpoints.Retain(path, policy, now);
            Assert.DoesNotContain(SqliteHistoryCheckpoints.List(path), item => string.Equals(item.Id, id, StringComparison.Ordinal));
        }
        else
        {
            Assert.True(SqliteHistoryCheckpoints.StoreCompressed(path, prepared));
            Assert.Single(SqliteHistoryCheckpoints.List(path), item => item.Compressed);
        }
        Assert.False(SqliteHistoryCheckpoints.StoreCompressed(path, prepared));
        Assert.Null(SqliteHistoryCheckpoints.Compress(path, id));
        Assert.Equal(2, SqliteHistoryCheckpoints.List(path).Length);
    }

    /// <summary>一時領域が tmpfs の場合も、WAL に必要な固定ディスクを選びます。</summary>
    /// <returns>試験ごとの保存先を作成する親ディレクトリです。</returns>
    private static string WalParent()
    {
        foreach (string parent in new[] { Path.GetTempPath(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
        {
            if (Directory.Exists(parent) && new DriveInfo(parent).DriveType == DriveType.Fixed)
            {
                return parent;
            }
        }
        throw new InvalidOperationException("WAL の並行処理試験にはローカル固定ディスク上の一時ディレクトリが必要です。");
    }

    /// <summary>保存先に適用された方式を、書き換えずに確認します。</summary>
    private static void AssertJournal(string path, string expected)
    {
        using SqliteConnection connection = SqliteConnectionScope.Open(path, SqliteOpenMode.ReadWrite, usePooling: false);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal(expected, command.ExecuteScalar());
    }

    /// <summary>期待版を指定して一件の共有更新を確定します。</summary>
    /// <returns>保存した版です。</returns>
    private static async Task<string> SaveAsync(IDurableRepository store, string? expected, int number)
    {
        DurableReceipt saved = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, "number", expected, NodeValue.FromObject(number))]).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, saved.Outcome);
        return Assert.Single(saved.Entries).Version;
    }

    /// <summary>前の要求と同じ保持境界を使いつつ、新しい共有値を取り込みます。</summary>
    /// <returns>実際の保存先への取込み完了です。</returns>
    private static async Task ImportAsync(IDurableRepository store, string root, string key, DateTimeOffset now)
    {
        SqliteRepository source = new(Path.Combine(root, key + ".db"));
        await source.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, key, null, NodeValue.FromObject(key))]).ConfigureAwait(false);
        RepositorySnapshot snapshot = await source.ExportAsync().ConfigureAwait(false);
        HistoryRetentionBoundary boundary = new(new Dictionary<ERetentionCategory, DateTimeOffset>(), new Dictionary<ERetentionCategory, DateTimeOffset>(), default, now, RetirementFormat: 1);
        Assert.True(await store.ImportAsync(snapshot with { HistoryBoundary = boundary }).ConfigureAwait(false));
    }

    /// <summary>作成した本文を保存前に保持し、他の取引を割り込ませます。</summary>
    /// <returns>保存前の基準点です。</returns>
    private static SqliteHistoryCheckpoints.Prepared Prepare(string path, DateTimeOffset now)
    {
        using SqliteSession reader = new(path, write: false);
        return Assert.IsType<SqliteHistoryCheckpoints.Prepared>(SqliteHistoryCheckpoints.Prepare(reader, new(), now));
    }

    /// <summary>一覧の件数だけでなく、保存した基準点の検査値と中身を確認します。</summary>
    /// <returns>直近の基準点に実際に含まれる現在値と保持境界です。</returns>
    private static RepositorySnapshot ReadLatest(string path)
    {
        using SqliteSession session = new(path, write: false);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT payload,raw_length,hash,compressed FROM history_checkpoints ORDER BY rowid DESC LIMIT 1";
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return HistoryCheckpointCodec.Decode((byte[])reader.GetValue(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3) != 0);
    }
}
