using System.Runtime.ExceptionServices;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.State;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>実ファイルの置換を境に、未確定の候補と確定済みの変更を区別します。</summary>
public sealed class JsonReplacementTests
{
    private static string Scope => "state:cluster";
    private static string Key => "cue";

    /// <summary>通常の保存では本体、結果の版と購読通知が一致します。</summary>
    /// <returns>同じ操作の再照会で重複通知がないことも確認します。</returns>
    [Fact]
    public Task NormalSavePublishesOnceAsync() => SaveAsync(null);

    /// <summary>別の読み手が置換を妨げた直後に閉じても、履歴や保存版を作り直しません。</summary>
    /// <returns>一度目の候補ファイルと確定した本文のバイト列、保持される結果、通知を照合します。</returns>
    [WindowsTheory]
    [InlineData(FileShare.ReadWrite)]
    [InlineData(FileShare.ReadWrite | FileShare.Delete)]
    public Task ReaderClosesAfterFailedMoveAsync(FileShare sharing) => SaveAsync(sharing);

    /// <summary>失敗時点のフラッシュ済み本文を取得し、変更を一回だけ確定します。</summary>
    /// <returns>次の変更を通知する前に同じ版を二回受け取らないことを確認します。</returns>
    private static async Task SaveAsync(FileShare? sharing, CancellationToken cancellationToken = default)
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.json");
        JsonFileRepository store = new(path);
        DurableEntry first = await SaveInitialAsync(store, cancellationToken).ConfigureAwait(false);
        using DurableStateSubscription watch = store.SubscribeState(Scope, Key);
        watch.Initialize(first);
        Guid id = Guid.NewGuid();
        DurableMutation[] changes = [new(Scope, Key, first.Version, NodeValue.FromObject(2))];
        DurableReceipt result;
        if (sharing is { } mode)
        {
            byte[]? staged = null;
            result = await WhileOpenAsync(path, mode, reader =>
            {
                staged = File.ReadAllBytes(path + ".staging");
                reader.Dispose();
            }, () => store.ApplyBatchAsync(id, changes, cancellationToken).AsTask(), cancellationToken).ConfigureAwait(false);
            if (mode == FileShare.ReadWrite || staged is not null)
            {
                Assert.NotNull(staged);
                Assert.Equal(staged, await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
            }
        }
        else
        {
            result = await store.ApplyBatchAsync(id, changes, cancellationToken).ConfigureAwait(false);
        }
        Assert.Equal(EOutcome.Succeeded, result.Outcome);
        DurableEntry updated = Assert.Single(result.Entries);
        Assert.Equal(first.Version, updated.ParentVersion);
        Assert.Equal(2, updated.Value!.Json.GetInt32());
        Assert.Equal(updated.Version, (await new JsonFileRepository(path).ReadAsync(Scope, Key, cancellationToken).ConfigureAwait(false))?.Version);
        await AssertNotifiedOnceAsync(store, watch, id, changes, updated, cancellationToken).ConfigureAwait(false);
        Assert.False(File.Exists(path + ".staging"));
    }

    /// <summary>占有が続いた場合や呼び出し元が取り消した場合は、旧版も購読状態も変更しません。</summary>
    /// <returns>失敗した操作の結果が存在せず、次の別操作だけが通知されることを確認します。</returns>
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedMoveDoesNotCommitAsync(bool cancel)
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.json");
        JsonFileRepository store = new(path);
        DurableEntry first = await SaveInitialAsync(store).ConfigureAwait(true);
        byte[] before = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
        using DurableStateSubscription watch = store.SubscribeState(Scope, Key);
        watch.Initialize(first);
        Guid id = Guid.NewGuid();
        DurableMutation[] changes = [new(Scope, Key, first.Version, NodeValue.FromObject(2))];
        using CancellationTokenSource caller = new();
        bool rejected = false;
        Exception? failure = await Record.ExceptionAsync(() => WhileOpenAsync(path, FileShare.ReadWrite, _ =>
        {
            rejected = true;
            if (cancel)
            {
                caller.Cancel();
            }
        }, () => store.ApplyBatchAsync(id, changes, caller.Token).AsTask())).ConfigureAwait(true);
        Assert.True(rejected);
        if (cancel)
        {
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
        }
        else
        {
            Assert.True(failure is UnauthorizedAccessException or IOException);
            Assert.True((failure.HResult & 0xffff) is 5 or 32 or 33);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(path).ConfigureAwait(true));
        Assert.Null(await store.ReadReceiptAsync(id).ConfigureAwait(true));
        Assert.Equal(first.Version, (await store.ReadAsync(Scope, Key).ConfigureAwait(true))?.Version);
        DurableReceipt next = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, first.Version, NodeValue.FromObject(3))]).ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        Assert.Equal(Assert.Single(next.Entries).Version, (await watch.ReadAsync(timeout.Token).ConfigureAwait(true)).Version);
    }

    /// <summary>読み取り専用の保存先は、属性を解除したり直接上書きしたりせずにエラーを返します。</summary>
    /// <returns>確定前に拒否され、旧版と書き込み禁止の属性が残ることを確認します。</returns>
    [WindowsFact]
    public async Task ReadOnlyDestinationRejectsReplacementAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.json");
        JsonFileRepository store = new(path);
        DurableEntry first = await SaveInitialAsync(store).ConfigureAwait(true);
        byte[] before = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
        Guid id = Guid.NewGuid();
        FileAttributes attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            Exception? failure = await Record.ExceptionAsync(() => store.ApplyBatchAsync(id, [new(Scope, Key, first.Version, NodeValue.FromObject(2))]).AsTask()).ConfigureAwait(true);
            Assert.True(failure is UnauthorizedAccessException or IOException);
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(before, await File.ReadAllBytesAsync(path).ConfigureAwait(true));
            Assert.Null(await store.ReadReceiptAsync(id).ConfigureAwait(true));
        }
        finally
        {
            File.SetAttributes(path, attributes);
        }
    }

    /// <summary>本体の置換後に初期化記録の作成だけが失敗しても、確定済みの通知を失いません。</summary>
    /// <returns>同じ操作で記録を修復した際に、本体を上書きせず結果と通知が一回分だけ残ることを確認します。</returns>
    [Fact]
    public async Task MarkerFailurePreservesCommittedReceiptAndNotificationAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.json"), marker = path + ".initialized";
        Directory.CreateDirectory(marker);
        JsonFileRepository store = new(path);
        using DurableStateSubscription watch = store.SubscribeState(Scope, Key);
        watch.Initialize(null);
        Guid id = Guid.NewGuid();
        DurableMutation[] changes = [new(Scope, Key, null, NodeValue.FromObject(1))];
        IOException failure = await Assert.ThrowsAsync<IOException>(() => store.ApplyBatchAsync(id, changes).AsTask());
        Assert.True(failure.InnerException is IOException or UnauthorizedAccessException);
        Directory.Delete(marker);
        DurableReceipt committed = Assert.IsType<DurableReceipt>(await store.ReadReceiptAsync(id).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, committed.Outcome);
        await AssertNotifiedOnceAsync(store, watch, id, changes, Assert.Single(committed.Entries));
        Assert.True(File.Exists(marker));
    }

    /// <summary>保存先切替時に古い取込みファイルが占有されていた場合も、同じ候補の置換から再開します。</summary>
    /// <returns>実データの取込みと未完了記録の解消を確認します。</returns>
    [WindowsFact]
    public async Task RoutedImportReusesStagingAfterReaderClosesAsync()
    {
        using MediaTestFiles files = new();
        string directory = Path.Combine(files.Root, "target");
        IDurableRepository destination = await RepositoryFactory.CreateAsync(directory, "to", new(EStorageBackend.Json)).ConfigureAwait(true);
        JsonFileRepository store = new(Path.Combine(files.Root, "original.json"));
        DurableEntry original = await SaveInitialAsync(store).ConfigureAwait(true);
        RepositorySnapshot snapshot = await store.ExportAsync().ConfigureAwait(true);
        string path = Path.Combine(directory, "routing-import.json");
        await File.WriteAllTextAsync(path, "orphaned").ConfigureAwait(true);
        Assert.True(await WhileOpenAsync(path, FileShare.ReadWrite, reader => reader.Dispose(), () => destination.ImportAsync(snapshot).AsTask()).ConfigureAwait(true));
        Assert.Equal(original.Version, (await destination.ReadAsync(Scope, Key).ConfigureAwait(true))?.Version);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(Path.Combine(directory, "routing-next.json")));
    }

    /// <summary>確定結果を再照会してから別の変更を行い、通知順と版の一意性を確認します。</summary>
    /// <returns>重複通知や未確定の版が混じっていないことを検証します。</returns>
    private static async Task AssertNotifiedOnceAsync(JsonFileRepository store, DurableStateSubscription watch, Guid id, DurableMutation[] changes,
        DurableEntry updated, CancellationToken cancellationToken = default){
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Assert.Equal(updated.Version, (await watch.ReadAsync(timeout.Token).ConfigureAwait(false)).Version);
        Assert.Equal(updated.Version, Assert.Single((await store.ApplyBatchAsync(id, changes, timeout.Token).ConfigureAwait(false)).Entries).Version);
        DurableReceipt next = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, updated.Version, NodeValue.FromObject(3))], timeout.Token).ConfigureAwait(false);
        Assert.Equal(Assert.Single(next.Entries).Version, (await watch.ReadAsync(timeout.Token).ConfigureAwait(false)).Version);
    }

    /// <summary>置き換え対象の初期値を保存します。</summary>
    /// <returns>元のファイルにある版です。</returns>
    private static async Task<DurableEntry> SaveInitialAsync(JsonFileRepository store, CancellationToken cancellationToken = default)
        => Assert.Single((await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, null, NodeValue.FromObject(1))], cancellationToken).ConfigureAwait(false)).Entries);

    /// <summary>導入試験と同様、実際の共有違反を検出してから読み手を閉じます。固定時間の待機には依存しません。</summary>
    /// <returns>別の試験や別の実行コンテキストの例外を拾わず、対象の処理だけを待ちます。</returns>
    private static async Task<T> WhileOpenAsync<T>(string path, FileShare sharing, Action<FileStream> blocked, Func<Task<T>> operation, CancellationToken cancellationToken = default)
    {
        using FileStream reader = new(path, FileMode.Open, FileAccess.Read, sharing);
        AsyncLocal<bool> observing = new();
        ExceptionDispatchInfo? observationFailure = null;
        void Observe(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (observing.Value && args.Exception is IOException or UnauthorizedAccessException && (args.Exception.HResult & 0xffff) is 5 or 32 or 33)
            {
                observing.Value = false;
                try
                {
                    blocked(reader);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    observationFailure = ExceptionDispatchInfo.Capture(error);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        AppDomain.CurrentDomain.FirstChanceException += Observe;
        observing.Value = true;
        try
        {
            T result = await operation().ConfigureAwait(false);
            observationFailure?.Throw();
            return result;
        }
        finally
        {
            observing.Value = false;
            AppDomain.CurrentDomain.FirstChanceException -= Observe;
        }
    }
}
