using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence.History;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>実行経路と独立して少量の確定履歴を圧縮し、失敗を通常処理の再実行へ置き換えません。</summary>
public sealed class HistoryArchiveService : IDisposable
{
    private readonly SqliteRepository? sqlite;
    private readonly JsonFileRepository? json;
    private readonly RoutedRepository? routed;
    private readonly SemaphoreSlim working = new(1, 1);
    private string? problem;
    private bool reclaimPending = true;

    /// <summary>未使用のSQLiteファイルを新たに作らず、既存の用途割当から対象を取得します。</summary>
    public HistoryArchiveService(IDurableRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        routed = repository as RoutedRepository;
        sqlite = repository as SqliteRepository ?? routed?.HistoryStore;
        json = repository as JsonFileRepository ?? routed?.JsonHistoryStore;
    }

    /// <summary>共通保持の一単位として、基準点・圧縮・期限削除を順に確定します。</summary>
    /// <returns>今回削除した本文件数です。</returns>
    public async Task<int> MaintainAsync(HistoryArchiveOptions options, DataRetentionSettings retention, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(retention);
        options.Validate();
        retention.Validate();
        if (!options.Enabled)
        {
            return 0;
        }
        await working.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (IDurableRepository store in new IDurableRepository?[] { json, sqlite }.OfType<IDurableRepository>())
            {
                DurableEntry? entry = await store.ReadAsync(RepositoryHistoryGuard.Scope, "boundary", cancellationToken).ConfigureAwait(false);
                HistoryRetentionBoundary? boundary = entry?.Value?.Json.Deserialize<HistoryRetentionBoundary>();
                if (boundary is not null && now < boundary.OperationBefore)
                {
                    // 既存境界は再実行防止に必要なので戻しません。現在の基準より先の境界を
                    // 引き継いでいる間は、追加の削除や索引の回収だけを保留します。
                    Hold("History.RetentionClockUnconfirmed");
                    return 0;
                }
            }
            int jsonRemoved = 0;
            if (json is not null)
            {
                jsonRemoved = await AccessAsync(() => json.MaintainHistory(retention, now, options.BatchRecords, routed?.FileTransactionStore as SqliteRepository, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            if (sqlite is null)
            {
                Volatile.Write(ref problem, null);
                return jsonRemoved;
            }
            if (!await CaptureCheckpointAsync(sqlite.HistoryPath, retention, now, cancellationToken).ConfigureAwait(false))
            {
                // 作成中に取込みが進んだ場合、次の巡回で新しい基準点を確認してから履歴を整理します。
                return jsonRemoved;
            }
            HistoryRow[] rows = await AccessAsync(() => SqliteHistoryArchive.PrepareRetained(sqlite.HistoryPath, options, retention, now, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (rows.Length != 0)
            {
                int moved = await ArchiveRowsAsync(sqlite.HistoryPath, rows, now, true, cancellationToken).ConfigureAwait(false);
                reclaimPending |= moved != 0;
            }
            int removed = await AccessAsync(() => SqliteHistoryRetirement.DeleteOne(sqlite.HistoryPath, retention, now, routed?.FileTransactionStore as JsonFileRepository, cancellationToken), cancellationToken).ConfigureAwait(false);
            removed += await AccessAsync(() => SqliteHistoryHotDeletion.DeleteOne(sqlite.HistoryPath, retention, now, routed?.FileTransactionStore as JsonFileRepository, cancellationToken), cancellationToken).ConfigureAwait(false);
            string? raw = await AccessAsync(() => SqliteHistoryCheckpoints.Retain(sqlite.HistoryPath, retention, now, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (raw is not null)
            {
                SqliteHistoryCheckpoints.Compressed? compressed = await RunCheckpointAsync(() => SqliteHistoryCheckpoints.Compress(sqlite.HistoryPath, raw, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (compressed is not null)
                {
                    await AccessAsync(() => SqliteHistoryCheckpoints.StoreCompressed(sqlite.HistoryPath, compressed, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
            reclaimPending |= removed != 0;
            await ReclaimAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref problem, null);
            return removed + jsonRemoved;
        }
        finally
        {
            working.Release();
        }
    }

    /// <summary>取込み途中の状態を読まず、かつ基準点の準備中も実行結果を保存できるようにします。</summary>
    /// <returns>基準点の作成が不要か、読取り時の要求を確定できた場合に true を返します。</returns>
    private async Task<bool> CaptureCheckpointAsync(string path, DataRetentionSettings retention, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // SqliteSession は開始時に保存形式を読み、SQLite の読取り時点を固定します。
        // 保存先をまたぐ取込みとの排他はここまでで十分です。列挙やハッシュ計算まで
        // 排他を続けると、完了した遠隔実行の記録も保存できず、受付枠を使い切ります。
        SqliteHistoryCheckpoints.Prepared? prepared;
        using (SqliteSession reader = await AccessAsync(() => new SqliteSession(path, write: false), cancellationToken).ConfigureAwait(false))
        {
            Func<SqliteHistoryCheckpoints.Prepared?>? prepare = SqliteHistoryCheckpoints.Plan(reader, retention, now, cancellationToken);
            if (prepare is null)
            {
                return true;
            }
            prepared = await RunCheckpointAsync(prepare, cancellationToken).ConfigureAwait(false);
        }
        return prepared is null || await AccessAsync(() => SqliteHistoryCheckpoints.Publish(path, prepared, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存待ちを処理するスレッドを基準点の生成や圧縮で占有しないようにします。</summary>
    /// <returns>保守の呼出元が完了まで待機する一件分の処理です。</returns>
    private static Task<T> RunCheckpointAsync<T>(Func<T> operation, CancellationToken cancellationToken = default)
    {
        // 排他の取得を待った後は、実行結果の保存と保守が同じプールで再開します。
        // ワーカーが少ないと排他を解いても保存が進まないため、基準点の処理が必要な回だけ分離します。
        return Task.Factory.StartNew(operation, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>背景保守を保留した理由を保存本文や例外文字列を含めずに表示します。</summary>
    public void Hold(string reason) => Volatile.Write(ref problem, reason);

    /// <summary>基準点の区間と実保存量を取得します。</summary>
    /// <returns>新しい順の基準点です。</returns>
    public Task<IReadOnlyList<HistoryCheckpointInfo>> ReadCheckpointsAsync(CancellationToken cancellationToken = default)
    {
        if (sqlite is null)
        {
            return AccessAsync<IReadOnlyList<HistoryCheckpointInfo>>(() => json?.HistoryCheckpoints() ?? [], cancellationToken);
        }
        return AccessAsync<IReadOnlyList<HistoryCheckpointInfo>>(() => SqliteHistoryCheckpoints.List(sqlite.HistoryPath).Concat(json?.HistoryCheckpoints() ?? []).OrderByDescending(checkpoint => checkpoint.CreatedAt).Take(100).ToArray(), cancellationToken);
    }

    /// <summary>同時に一処理だけを所有し、圧縮のCPU処理では保存先の排他を解放します。</summary>
    /// <returns>今回、本文を圧縮へ移した件数です。</returns>
    public async Task<int> ArchiveOnceAsync(HistoryArchiveOptions options, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (sqlite is null || !options.Enabled)
        {
            return 0;
        }
        await working.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            HistoryRow[] rows = await AccessAsync(() => SqliteHistoryArchive.Prepare(sqlite.HistoryPath, options, now, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (rows.Length == 0)
            {
                await ReclaimAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref problem, null);
                return 0;
            }
            int moved = await ArchiveRowsAsync(sqlite.HistoryPath, rows, now, false, cancellationToken).ConfigureAwait(false);
            reclaimPending |= moved != 0;
            await ReclaimAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref problem, null);
            return moved;
        }
        finally
        {
            working.Release();
        }
    }

    /// <summary>通常の履歴保守と単発の圧縮で、元の行を置き換える取引だけを排他の対象にします。</summary>
    /// <returns>検証後も内容が一致し、予約や未確定の操作に使われていない行の移動件数です。</returns>
    private async Task<int> ArchiveRowsAsync(string path, HistoryRow[] rows, DateTimeOffset now, bool retained, CancellationToken cancellationToken = default)
    {
        Func<int> commit = await Task.Run(() => SqliteHistoryArchive.PrepareCommit(path, rows, now, retained, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await AccessAsync(commit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>一回ごとの失敗を診断へ残し、次の周期にも所有された処理だけを試みます。</summary>
    /// <returns>Coreの停止までの有限処理の繰返しです。</returns>
    public async Task RunAsync(HistoryArchiveOptions options, Func<bool> idle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(idle);
        options.Validate();
        if (sqlite is null || !options.Enabled)
        {
            return;
        }
        int delaySeconds = 1;
        DateTimeOffset retryAt = DateTimeOffset.MinValue;
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!idle() || DateTimeOffset.UtcNow < retryAt)
            {
                continue;
            }
            try
            {
                await ArchiveOnceAsync(options, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                delaySeconds = 1;
            }
            catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                Volatile.Write(ref problem, "History.ArchiveUnconfirmed");
                retryAt = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
                delaySeconds = Math.Min(60, delaySeconds * 2);
            }
        }
    }

    /// <summary>実ファイルと空き領域を区別し、圧縮だけで物理ファイルが縮んだとは表示しません。</summary>
    /// <returns>既存の履歴保存先についての小さい統計です。</returns>
    public Task<HistoryArchiveStatus> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        if (sqlite is null)
        {
            return AccessAsync(() => json?.HistoryStatus(Volatile.Read(ref problem)) ?? new HistoryArchiveStatus(false, 0, 0, 0, 0, 0, 0, 0, Volatile.Read(ref problem)), cancellationToken);
        }
        return AccessAsync(() => ReadStatus(sqlite.HistoryPath), cancellationToken);
    }

    /// <summary>所有した背景処理の終了後に、保守操作の排他を解放します。</summary>
    public void Dispose() => working.Dispose();

    /// <summary>DBの一括再構築を行わず、対応済みの空きページだけを有限回収します。</summary>
    /// <returns>今回の小さい回収単位の完了です。</returns>
    private async Task ReclaimAsync(CancellationToken cancellationToken = default)
    {
        if (reclaimPending && sqlite is not null)
        {
            reclaimPending = await AccessAsync(() => SqliteHistoryRestore.Reclaim(sqlite.HistoryPath, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>取込み途中の領域を別の媒体から参照しないようにします。</summary>
    /// <returns>実保存先が確認した処理結果です。</returns>
    private Task<T> AccessAsync<T>(Func<T> operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return routed is null ? Task.FromResult(operation())
                              : routed.HistoryAccessAsync(operation, cancellationToken);
    }

    /// <summary>索引件数とページ情報だけを読み、大きな本文を展開しません。</summary>
    /// <returns>この保存先の使用状況です。</returns>
    private HistoryArchiveStatus ReadStatus(string path)
    {
        using SqliteSession session = new(path, write: false);
        using SqliteCommand command = session.HistoryCommand();
        command.CommandText = "SELECT COUNT(*) FROM history_candidates";
        long hot = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*) FROM history_index";
        long archived = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*) FROM records WHERE rowid>(SELECT last_rowid FROM history_scan WHERE id=1)";
        long unindexed = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*) FROM history_candidates WHERE reviewed_hash IS NOT NULL AND eligible_after=9223372036854775807";
        long protectedHot = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*) FROM history_legacy_formats";
        long legacy = (long)command.ExecuteScalar()!;
        command.CommandText = """
            SELECT COUNT(*) FROM history_candidates c JOIN records r ON r.kind=c.kind AND r.key=c.key
            WHERE c.reviewed_hash IS NULL OR r.rowid>(SELECT last_rowid FROM history_legacy_scan WHERE id=1)
            """;
        long unreviewed = (long)command.ExecuteScalar()!;
        command.CommandText = "SELECT COUNT(*),COALESCE(SUM(length(data)),0),COALESCE(SUM(raw_length),0) FROM history_blocks";
        long blocks, compressed, expanded;
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            reader.Read();
            blocks = reader.GetInt64(0);
            compressed = reader.GetInt64(1);
            expanded = reader.GetInt64(2);
        }
        command.CommandText = "PRAGMA page_size";
        long page = (long)command.ExecuteScalar()!;
        command.CommandText = "PRAGMA page_count";
        long total = (long)command.ExecuteScalar()! * page;
        command.CommandText = "PRAGMA freelist_count";
        long free = (long)command.ExecuteScalar()! * page;
        return new(true, hot, archived, blocks, compressed, expanded, total, free, Volatile.Read(ref problem), unindexed, protectedHot, legacy, unreviewed);
    }
}
