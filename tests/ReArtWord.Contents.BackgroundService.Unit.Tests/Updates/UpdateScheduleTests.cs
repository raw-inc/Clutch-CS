using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Updates;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>日時到来・取消競合・再起動後の非再実行を確認します。</summary>
public sealed class UpdateScheduleTests
{
    /// <summary>予約変更は保存版で競合し、同じ変更IDの再送は元結果だけを返します。</summary>
    /// <returns>登録・変更・元ID照会の確認です。</returns>
    [Fact]
    public async Task ChangesCompareVersionsAndReplayOriginalResultAsync()
    {
        using UpdateTestScope scope = new();
        ScheduleLauncher launcher = new();
        UpdateScheduleStore store = new(new JsonFileRepository(Path.Combine(scope.Root, "state.json")), "owner", launcher);
        UpdateScheduleRequest request = Request();
        UpdateScheduleResult first = await store.SaveAsync(request).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, first.Outcome);
        Assert.Equal(first.View!.Version, (await store.OperationAsync(request.OperationId).ConfigureAwait(true))!.View!.Version);
        Assert.Equal(first.View!.Version, (await store.SaveAsync(request).ConfigureAwait(true)).View!.Version);
        Assert.Equal(1, launcher.Validations);
        Assert.Equal(EOutcome.NotExecuted, (await store.SaveAsync(request with { Plan = request.Plan with { MaximumDelaySeconds = 1 } }).ConfigureAwait(true)).Outcome);
        UpdateScheduleResult changed = await store.SaveAsync(request with { OperationId = Guid.NewGuid(), ExpectedVersion = first.View.Version, Plan = request.Plan with { MaximumDelaySeconds = 120 } }).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, changed.Outcome);
        Assert.Equal(EOutcome.NotExecuted, (await store.CancelAsync(new(Guid.NewGuid(), request.Plan.Update.OperationId, first.View.Version)).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await store.CancelAsync(new(Guid.NewGuid(), request.Plan.Update.OperationId, changed.View!.Version)).ConfigureAwait(true)).Outcome);
        await new UpdateScheduler(store, launcher, () => true, new ScheduleClock(request.Plan.StartAt)).TickAsync().ConfigureAwait(true);
        Assert.Equal(0, launcher.Starts);
    }

    /// <summary>再起動しても保存予約を復元し、猶予内に一回開始します。</summary>
    /// <returns>永続復元から元更新の完了照会までの確認です。</returns>
    [Fact]
    public async Task RestartStartsPendingScheduleOnceAndObservesCompletionAsync()
    {
        using UpdateTestScope scope = new();
        string path = Path.Combine(scope.Root, "state.json");
        ScheduleLauncher launcher = new();
        UpdateScheduleStore store = new(new JsonFileRepository(path), "owner", launcher);
        UpdateScheduleRequest request = Request();
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(request).ConfigureAwait(true)).Outcome);
        ScheduleClock clock = new(request.Plan.StartAt.AddSeconds(-1));
        store = new(new JsonFileRepository(path), "owner", launcher);
        UpdateScheduler scheduler = new(store, launcher, () => true, clock);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(0, launcher.Starts);
        clock.Now = request.Plan.StartAt.AddSeconds(5);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(1, launcher.Starts);
        launcher.Result = new(request.Plan.Update, EOutcome.Succeeded, true, []);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(EUpdateScheduleState.Completed, (await store.ReadAsync(request.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        await new UpdateScheduler(store, launcher, () => true, clock).TickAsync().ConfigureAwait(true);
        Assert.Equal(1, launcher.Starts);
    }

    /// <summary>開始時に応答を失った更新は、新しい監視でも起動し直しません。</summary>
    /// <returns>不明状態の元ID照会です。</returns>
    [Fact]
    public async Task LostStartResponseDoesNotReplayAfterRestartAsync()
    {
        using UpdateTestScope scope = new();
        ScheduleLauncher launcher = new() { FailAfterStart = true };
        UpdateScheduleStore store = new(new JsonFileRepository(Path.Combine(scope.Root, "state.json")), "owner", launcher);
        UpdateScheduleRequest request = Request();
        await store.SaveAsync(request).ConfigureAwait(true);
        ScheduleClock clock = new(request.Plan.StartAt);
        await new UpdateScheduler(store, launcher, () => true, clock).TickAsync().ConfigureAwait(true);
        Assert.Equal(EUpdateScheduleState.Unconfirmed, (await store.ReadAsync(request.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        await new UpdateScheduler(store, launcher, () => true, clock).TickAsync().ConfigureAwait(true);
        Assert.Equal(1, launcher.Starts);
        Assert.Equal(EOutcome.Unknown, (await store.ReadAsync(request.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.Outcome);
    }

    /// <summary>起点の保留は猶予まで待ち、期限切れの予約を後から実行しません。</summary>
    /// <returns>遅延と未実行確定です。</returns>
    [Fact]
    public async Task UnavailableOwnerExpiresWithoutStartingAsync()
    {
        using UpdateTestScope scope = new();
        ScheduleLauncher launcher = new();
        UpdateScheduleStore store = new(new JsonFileRepository(Path.Combine(scope.Root, "state.json")), "owner", launcher);
        UpdateScheduleRequest request = Request();
        await store.SaveAsync(request).ConfigureAwait(true);
        ScheduleClock clock = new(request.Plan.StartAt);
        await new UpdateScheduler(store, launcher, () => false, clock).TickAsync().ConfigureAwait(true);
        Assert.Equal(EUpdateScheduleState.Waiting, (await store.ReadAsync(request.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        clock.Now = request.Plan.StartAt.AddSeconds(request.Plan.MaximumDelaySeconds + 1);
        await new UpdateScheduler(store, launcher, () => true, clock).TickAsync().ConfigureAwait(true);
        Assert.Equal(EUpdateScheduleState.Expired, (await store.ReadAsync(request.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        Assert.Equal(0, launcher.Starts);
    }

    /// <summary>元の更新を予約側が確認するまで、手動更新とは別に完了結果を保護します。</summary>
    /// <returns>圧縮と期限削除を経た後の結果、次の起動、確認後の回収を検証します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Sqlite, EUpdateScheduleState.Running, EOutcome.Succeeded)]
    [InlineData(EStorageBackend.Json, EStorageBackend.Json, EUpdateScheduleState.Running, EOutcome.Failed)]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Json, EUpdateScheduleState.Starting, EOutcome.NotExecuted)]
    [InlineData(EStorageBackend.Json, EStorageBackend.Sqlite, EUpdateScheduleState.Starting, EOutcome.Failed)]
    [InlineData(EStorageBackend.Sqlite, EStorageBackend.Json, EUpdateScheduleState.Unconfirmed, EOutcome.Succeeded)]
    [InlineData(EStorageBackend.Json, EStorageBackend.Sqlite, EUpdateScheduleState.Unconfirmed, EOutcome.NotExecuted)]
    public async Task RetainResultUntilScheduleConfirmsItAsync(EStorageBackend storage, EStorageBackend runtime, EUpdateScheduleState state, EOutcome outcome)
    {
        using UpdateTestScope scope = new();
        PersistenceOptions options = new(storage, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Runtime] = runtime });
        IDurableRepository repository = await RepositoryFactory.CreateAsync(scope.Root, "owner", options).ConfigureAwait(true);
        ScheduleLauncher launcher = new() { Repository = repository, FailAfterStart = state == EUpdateScheduleState.Unconfirmed };
        UpdateScheduleStore store = new(repository, "owner", launcher);
        UpdateScheduleRequest original = Request();
        Guid id = original.Plan.Update.OperationId;
        UpdateScheduleResult accepted = await store.SaveAsync(original).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, accepted.Outcome);
        ScheduleClock clock = new(original.Plan.StartAt);
        if (state == EUpdateScheduleState.Starting)
        {
            // 起動直後に Core が停止し、起動応答を保存できなかった状態を作ります。
            UpdateScheduleView pending = accepted.View!;
            ScheduledUpdate starting = pending.Schedule with { State = state, Outcome = EOutcome.Unknown };
            Assert.Equal(EOutcome.Succeeded, (await store.WriteAsync(pending.Version, starting).ConfigureAwait(true)).Outcome);
        }
        else
        {
            await new UpdateScheduler(store, launcher, () => true, clock).TickAsync().ConfigureAwait(true);
        }
        Assert.Equal(state, (await store.ReadAsync(id).ConfigureAwait(true))!.Schedule.State);
        ClusterUpdateStatus completed = await CompleteAsync(repository, original.Plan.Update, outcome).ConfigureAwait(true);
        ClusterUpdateStatus manual = await CompleteAsync(repository, Request().Plan.Update, EOutcome.Succeeded).ConfigureAwait(true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await MaintainAsync(repository, now, [0, 9, 32]).ConfigureAwait(true);
        Assert.Null(await launcher.ReadAsync(manual.Request.OperationId).ConfigureAwait(true));
        Assert.Equal(ContractJson.Hash(completed), ContractJson.Hash(await launcher.ReadAsync(id).ConfigureAwait(true)));

        clock.Now = now.AddDays(32);
        ScheduleLauncher resumed = new() { Repository = repository };
        UpdateScheduleStore restarted = new(repository, "owner", resumed);
        UpdateScheduleRequest next = Request();
        next = next with { Plan = next.Plan with { StartAt = clock.Now } };
        Assert.Equal(EOutcome.Succeeded, (await restarted.SaveAsync(next).ConfigureAwait(true)).Outcome);
        UpdateScheduler scheduler = new(restarted, resumed, () => true, clock);
        await scheduler.TickAsync().ConfigureAwait(true);
        await scheduler.TickAsync().ConfigureAwait(true);
        ScheduledUpdate observed = (await restarted.ReadAsync(id).ConfigureAwait(true))!.Schedule;
        Assert.Equal(EUpdateScheduleState.Completed, observed.State);
        Assert.Equal(outcome, observed.Outcome);
        Assert.Equal(ContractJson.Hash(completed), ContractJson.Hash(observed.Update));
        Assert.Equal(1, resumed.Starts);
        Assert.Equal(next.Plan.Update.OperationId, resumed.LastStarted);
        await MaintainAsync(repository, now, [35]).ConfigureAwait(true);
        Assert.Null(await resumed.ReadAsync(id).ConfigureAwait(true));
        Assert.Equal(ContractJson.Hash(completed), ContractJson.Hash((await restarted.ReadAsync(id).ConfigureAwait(true))!.Schedule.Update));
    }

    /// <summary>前の更新を確認した時点が次の予約の期限なら、次の巡回まで持ち越せません。</summary>
    /// <returns>期限ちょうどなら開始でき、期限を過ぎていれば開始しないことを確認します。</returns>
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(60, 60, true)]
    [InlineData(60, 61, false)]
    public async Task ConfirmBeforeCheckingTheNextDeadlineAsync(int allowedSeconds, int elapsedSeconds, bool starts)
    {
        using UpdateTestScope scope = new();
        ScheduleLauncher launcher = new();
        UpdateScheduleStore store = new(new JsonFileRepository(Path.Combine(scope.Root, "state.json")), "owner", launcher);
        UpdateScheduleRequest original = Request(), next = Request();
        ScheduleClock clock = new(original.Plan.StartAt);
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(original).ConfigureAwait(true)).Outcome);
        UpdateScheduler scheduler = new(store, launcher, () => true, clock);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(1, launcher.Starts);
        launcher.Result = new(original.Plan.Update, EOutcome.Succeeded, true, []);
        next = next with { Plan = next.Plan with { StartAt = clock.Now.AddMinutes(1), MaximumDelaySeconds = allowedSeconds } };
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(next).ConfigureAwait(true)).Outcome);
        clock.Now = next.Plan.StartAt.AddSeconds(elapsedSeconds);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(EUpdateScheduleState.Completed, (await store.ReadAsync(original.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        Assert.Equal(starts ? EUpdateScheduleState.Running
                            : EUpdateScheduleState.Expired, (await store.ReadAsync(next.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        Assert.Equal(starts ? 2
                            : 1, launcher.Starts);
    }

    /// <summary>結果の照会中に予約の版が変わった場合は、完了を読み取っただけで次の更新を始めません。</summary>
    /// <returns>予約への保存が競合した巡回では後続予約を保留し、保存できた巡回でだけ開始します。</returns>
    [Fact]
    public async Task LosingTheCompletionWriteKeepsTheNextUpdateWaitingAsync()
    {
        using UpdateTestScope scope = new();
        ScheduleLauncher launcher = new();
        UpdateScheduleStore store = new(new JsonFileRepository(Path.Combine(scope.Root, "state.json")), "owner", launcher);
        UpdateScheduleRequest original = Request(), next = Request();
        ScheduleClock clock = new(original.Plan.StartAt);
        UpdateScheduler scheduler = new(store, launcher, () => true, clock);
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(original).ConfigureAwait(true)).Outcome);
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(next).ConfigureAwait(true)).Outcome);
        clock.Now = next.Plan.StartAt;
        launcher.Result = new(original.Plan.Update, EOutcome.Succeeded, true, []);
        launcher.OnRead = async token =>
        {
            UpdateScheduleView active = (await store.ReadAsync(original.Plan.Update.OperationId, token).ConfigureAwait(true))!;
            ScheduledUpdate other = active.Schedule with { State = EUpdateScheduleState.Unconfirmed };
            Assert.Equal(EOutcome.Succeeded, (await store.WriteAsync(active.Version, other, token).ConfigureAwait(true)).Outcome);
        };

        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(1, launcher.Starts);
        Assert.Equal(EUpdateScheduleState.Waiting, (await store.ReadAsync(next.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        launcher.OnRead = null;
        await scheduler.TickAsync().ConfigureAwait(true);
        Assert.Equal(2, launcher.Starts);
        Assert.Equal(next.Plan.Update.OperationId, launcher.LastStarted);
    }

    /// <summary>旧環境ですでに失われた結果と、同じ ID で内容の異なる結果を区別します。</summary>
    /// <returns>いずれも再起動せず、次の更新も並行して開始しないことを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite, false)]
    [InlineData(EStorageBackend.Json, false)]
    [InlineData(EStorageBackend.Sqlite, true)]
    [InlineData(EStorageBackend.Json, true)]
    public async Task MissingOrMismatchedResultKeepsTheReservationUnconfirmedAsync(EStorageBackend backend, bool mismatch)
    {
        using UpdateTestScope scope = new();
        IDurableRepository repository = await RepositoryFactory.CreateAsync(scope.Root, "owner", new(backend)).ConfigureAwait(true);
        ScheduleLauncher launcher = new() { Repository = repository };
        UpdateScheduleStore store = new(repository, "owner", launcher);
        UpdateScheduleRequest original = Request(), next = Request();
        ClusterUpdateRequest update = original.Plan.Update;
        if (mismatch)
        {
            update = update with { PeerIds = ["other"] };
        }
        await CompleteAsync(repository, update, EOutcome.Succeeded).ConfigureAwait(true);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // 先に履歴を整理し、旧版で結果を失った予約の開始記録を再現します。
        await MaintainAsync(repository, now, mismatch ? [0, 9]
                                                      : [0, 9, 32]).ConfigureAwait(true);
        ScheduledUpdate pending = new("owner", original.Plan, new Dictionary<string, Guid>(StringComparer.Ordinal) { ["target"] = Guid.NewGuid() },
            EUpdateScheduleState.Starting, EOutcome.Unknown);
        Assert.Equal(EOutcome.Succeeded, (await store.WriteAsync(null, pending).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(next).ConfigureAwait(true)).Outcome);
        ScheduleClock clock = new(next.Plan.StartAt);
        UpdateScheduler scheduler = new(store, launcher, () => true, clock);
        await scheduler.TickAsync().ConfigureAwait(true);
        await scheduler.TickAsync().ConfigureAwait(true);
        ScheduledUpdate current = (await store.ReadAsync(update.OperationId).ConfigureAwait(true))!.Schedule;
        Assert.Equal(EUpdateScheduleState.Unconfirmed, current.State);
        Assert.Equal(mismatch ? "schedule.originalRequestMismatch"
                              : "schedule.originalResultExpired", current.Reason);
        Assert.Equal(EUpdateScheduleState.Waiting, (await store.ReadAsync(next.Plan.Update.OperationId).ConfigureAwait(true))!.Schedule.State);
        Assert.Equal(0, launcher.Starts);
    }

    /// <summary>予約側の巡回とは独立して、更新側が確定した対象別の結果を保存します。</summary>
    /// <returns>予約側が照合する更新結果です。</returns>
    private static async Task<ClusterUpdateStatus> CompleteAsync(IDurableRepository repository, ClusterUpdateRequest request, EOutcome outcome)
    {
        Guid id = request.OperationId;
        EUpdatePhase phase = outcome == EOutcome.Succeeded ? EUpdatePhase.Completed
                                                           : EUpdatePhase.Failed;
        ClusterUpdateStatus result = new(request, outcome, true, [new(id, request.PeerIds.Single(), phase, outcome)]);
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(OperationIdentity.Create(),
            [new("updates", id.ToString("N"), null, ContractJson.ToValue(result))]).ConfigureAwait(true)).Outcome);
        return result;
    }

    /// <summary>システムの時計を変更せずに、履歴の整理だけを指定した日数分進めます。</summary>
    /// <returns>各時点での圧縮・期限削除の完了です。</returns>
    private static async Task MaintainAsync(IDurableRepository repository, DateTimeOffset now, int[] days)
    {
        using HistoryArchiveService archive = new(repository);
        DataRetentionSettings policy = new(7, null, new Dictionary<ERetentionCategory, RetentionWindow> { [ERetentionCategory.OperationHistory] = new(7, 30) });
        foreach (int day in days)
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(day)).ConfigureAwait(true);
            }
        }
    }

    /// <summary>圧縮ブロックに収まらず、通常の保存領域から直接整理される結果も予約の確認前には削除しません。</summary>
    /// <returns>未確認の結果の保護と、同じ大きさの手動更新の回収を確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task OversizedResultIsProtectedBeforeCompressionAsync(EStorageBackend backend)
    {
        using UpdateTestScope scope = new();
        IDurableRepository repository = await RepositoryFactory.CreateAsync(scope.Root, "owner", new(backend)).ConfigureAwait(true);
        ScheduleLauncher launcher = new() { Repository = repository };
        UpdateScheduleStore store = new(repository, "owner", launcher);
        UpdateScheduleRequest original = Request();
        Assert.Equal(EOutcome.Succeeded, (await store.SaveAsync(original).ConfigureAwait(true)).Outcome);
        await new UpdateScheduler(store, launcher, () => true, new ScheduleClock(original.Plan.StartAt)).TickAsync().ConfigureAwait(true);

        // 履歴ブロックの見積もりでは、JSON のエスケープを考慮して 1 文字を最大 6 バイトとして扱います。
        string detail = new('x', (HistoryBlockCodec.MaximumBytes / 6) + 1);
        ClusterUpdateRequest manual = Request().Plan.Update;
        foreach (ClusterUpdateRequest request in new[] { original.Plan.Update, manual })
        {
            ClusterUpdateStatus completed = new(request, EOutcome.Failed, true, [], detail);
            Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(OperationIdentity.Create(),
                [new("updates", request.OperationId.ToString("N"), null, ContractJson.ToValue(completed))]).ConfigureAwait(true)).Outcome);
        }
        await MaintainAsync(repository, DateTimeOffset.UtcNow, [0, 9, 32]).ConfigureAwait(true);
        Assert.Null(await launcher.ReadAsync(manual.OperationId).ConfigureAwait(true));
        ClusterUpdateStatus? result = await launcher.ReadAsync(original.Plan.Update.OperationId).ConfigureAwait(true);
        Assert.NotNull(result);
        Assert.Equal(detail.Length, result.Reason!.Length);
    }

    /// <summary>一回の予約を作成します。</summary>
    /// <returns>ファイル配置はfake launcherが検証する固定入力です。</returns>
    private static UpdateScheduleRequest Request()
    {
        ReleaseManifest release = new("new", "win-x64", "app.exe", [], ["old"]);
        ClusterUpdateRequest update = new(Guid.NewGuid(), release, Path.GetTempPath(), ["target"], EUpdateFailurePolicy.KeepCompatibleMixed);
        return new(Guid.NewGuid(), new(DateTimeOffset.UtcNow.AddMinutes(1), 60, update));
    }

    /// <summary>壁時計だけを試験が進めます。</summary>
    private sealed class ScheduleClock(DateTimeOffset now) : TimeProvider
    {
        /// <summary>試験で確認する現在時刻です。</summary>
        public DateTimeOffset Now
        {
            get; set;
        } = now;

        /// <summary>固定した共通時刻です。</summary>
        /// <returns>現在時刻です。</returns>
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>起動回数と元結果を観測できるUpdater境界です。</summary>
    private sealed class ScheduleLauncher : IUpdateScheduleLauncher
    {
        /// <summary>別プロセスの結果が保存されるときに使用する照会先です。</summary>
        internal IDurableRepository? Repository
        {
            get; init;
        }

        /// <summary>同じ予約を再実行していないか、起動回数と合わせて確認します。</summary>
        internal Guid LastStarted
        {
            get; private set;
        }

        /// <summary>照会応答が届く前に別の確認処理が予約を変更した状況を作ります。</summary>
        internal Func<CancellationToken, Task>? OnRead
        {
            get; set;
        }

        /// <summary>検証呼出し数です。</summary>
        internal int Validations
        {
            get; private set;
        }

        /// <summary>副作用開始を試みた回数です。</summary>
        internal int Starts
        {
            get; private set;
        }

        /// <summary>開始後の応答喪失を模擬します。</summary>
        internal bool FailAfterStart
        {
            get; init;
        }

        /// <summary>元IDで確認できる結果です。</summary>
        internal ClusterUpdateStatus? Result
        {
            get; set;
        }

        /// <summary>固定対象を検証します。</summary>
        /// <returns>実体スナップショットです。</returns>
        public Task<IReadOnlyDictionary<string, Guid>> ValidateAsync(ClusterUpdateRequest request, CancellationToken cancellationToken = default)
        {
            Validations++;
            return Task.FromResult<IReadOnlyDictionary<string, Guid>>(new Dictionary<string, Guid>(StringComparer.Ordinal) { ["target"] = Guid.NewGuid() });
        }

        /// <summary>起動済みかどうかを記録します。</summary>
        /// <returns>受付だけを示す結果です。</returns>
        public Task<ClusterUpdateStatus> StartScheduledAsync(ClusterUpdateRequest request, IReadOnlyDictionary<string, Guid> instances, CancellationToken cancellationToken = default)
        {
            Starts++;
            LastStarted = request.OperationId;
            if (FailAfterStart)
            {
                throw new IOException("lost after dispatch");
            }
            return Task.FromResult(new ClusterUpdateStatus(request, EOutcome.Unknown, false, []));
        }

        /// <summary>再実行せず既知結果だけを返します。</summary>
        /// <returns>確認できた元結果です。</returns>
        public async Task<ClusterUpdateStatus?> ReadAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            if (OnRead is not null)
            {
                await OnRead(cancellationToken).ConfigureAwait(false);
            }
            if (Repository is null)
            {
                return Result;
            }
            DurableEntry? entry = await Repository.ReadAsync("updates", operationId.ToString("N"), cancellationToken).ConfigureAwait(false);
            return entry?.Value?.Json.Deserialize<ClusterUpdateStatus>(ContractJson.Options);
        }
    }
}
