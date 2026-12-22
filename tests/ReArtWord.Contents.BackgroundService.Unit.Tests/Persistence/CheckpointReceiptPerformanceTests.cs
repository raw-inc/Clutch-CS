using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Testing.Performance;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ManagementTransport;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>実際の保存経路で、履歴保守と遠隔実行の完了記録が重なったときの受付状況を比較します。</summary>
[Collection("Performance"), Trait("Category", "Performance")]
public sealed class CheckpointReceiptPerformanceTests(ITestOutputHelper output)
{
    private const int Requests = 650;
    private const int Group = 65;
    private const string Scope = "state:cluster";
    private const string Blocked = "blocked";
    private const string Stopping = "stopping";
    private const string StoppedReason = "Execution.Stopping";
    private readonly Guid instance = Guid.NewGuid();

    /// <summary>基準点の要求あり・なしを交互に比較し、取込み中、ディスク停滞、停止開始も別に計測します。</summary>
    /// <returns>処理件数と保存結果を照合し、環境依存の時間や最大待ち件数は測定値として残します。</returns>
    [Fact]
    public async Task BurstsDuringCheckpointAndSyncPreserveEveryAcceptedEffectAsync()
    {
        using MediaTestFiles files = new();
        using RepositoryRuntime runtime = await RepositoryFactory.CreateRuntimeAsync(files.Root, "p", new());
        IDurableRepository store = runtime.Repository;
        using HistoryArchiveService archive = new(store);
        NodeValue value = NodeValue.FromObject(new string('x', 500000));
        for (int index = 0; index < 58; index++)
        {
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, index.ToString(CultureInfo.InvariantCulture), null, value)])).Outcome);
        }

        await archive.MaintainAsync(new(), new(), DateTimeOffset.UtcNow);
        Assert.Single(await archive.ReadCheckpointsAsync());
        await MeasureAsync(files.Root, store, "warmup", () => Task.CompletedTask);
        int imported = 0;
        foreach (bool required in new[] { false, true, true, false, true, false, false, true })
        {
            int before = (await archive.ReadCheckpointsAsync()).Count;
            string phase = "normal";
            if (required)
            {
                RepositorySnapshot next = await SnapshotAsync(files.Root, imported++);
                Assert.True(await store.ImportAsync(next));
                phase = "checkpoint";
            }
            await MeasureAsync(files.Root, store, phase, () => archive.MaintainAsync(new(), new(), DateTimeOffset.UtcNow));
            Assert.Equal(before + Convert.ToInt32(required), (await archive.ReadCheckpointsAsync()).Count);
        }

        DataRetentionSettings compress = new(Overrides: new Dictionary<ERetentionCategory, RetentionWindow> { [ERetentionCategory.Snapshots] = new(0, 30) });
        await MeasureAsync(files.Root, store, "compress", () => archive.MaintainAsync(new(), compress, DateTimeOffset.UtcNow.AddDays(1)));
        Assert.Single(await archive.ReadCheckpointsAsync(), item => item.Compressed);

        // 一件だけでは要求を投入する前に取込みが終わるため、独立した差分を連続で取り込みます。
        List<RepositorySnapshot> incoming = [];
        for (int index = 0; index < 16; index++)
        {
            incoming.Add(await SnapshotAsync(files.Root, imported++));
        }
        await MeasureAsync(files.Root, store, "sync", async () =>
        {
            foreach (RepositorySnapshot change in incoming)
            {
                Assert.True(await store.ImportAsync(change).ConfigureAwait(false));
            }
        });

        await MeasureAsync(files.Root, store, Blocked, () => Task.CompletedTask);
        await MeasureAsync(files.Root, store, Stopping, () => Task.CompletedTask);
    }

    /// <summary>非同期保存の空きがあっても、照合中の ID 数だけで受付を拒否した場合を判別できます。</summary>
    /// <returns>実際の上限での未実行、照合期間が過ぎた後の受付再開と拒否数の保持です。</returns>
    [Fact]
    public async Task KnownRequestLimitIsIndependentOfPendingWritesAsync()
    {
        using MediaTestFiles files = new();
        AdmissionTestClock clock = new();
        RuntimeRequestExecutor executor = new(new SqliteRepository(Path.Combine(files.Root, "requests.db")), "receipts:p", clock);
        int effects = 0;
        ClusterRequest Request() => ClusterRequest.Start("runtime.test", "p", instance, TimeSpan.FromMinutes(5), NodeValue.Null, clock);
        Task<ClusterResponse> Execute(ClusterRequest request, CancellationToken token)
        {
            effects++;
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded));
        }
        try
        {
            for (int index = 0; index < 1048576; index++)
            {
                ClusterRequest admitted = Request();
                Assert.True(executor.TryReserveDurable(admitted));
                executor.ReleaseDurableAdmission(admitted.Id);
            }
            ClusterRequest overflow = Request();
            Assert.False(executor.TryReserveDurable(overflow));
            ClusterResponse result = await executor.ExecuteAsync(overflow, Execute, true, true);
            Assert.Equal(EOutcome.NotExecuted, result.Outcome);
            Assert.Equal("Execution.BufferedReceiptCapacity", result.Reason);
            Assert.Equal(0, effects);
            JsonElement status = JsonSerializer.SerializeToElement(executor.Statistics);
            Assert.Equal(0, status.GetProperty("pending").GetInt32());
            Assert.Equal(1048576, status.GetProperty("knownRequests").GetInt32());

            // ID の有効期間は6分で、照合用の集合は次の分境界で解放されます。
            clock.Advance(TimeSpan.FromMinutes(7));
            Assert.Equal(EOutcome.Succeeded, (await executor.ExecuteAsync(Request(), Execute, true, true)).Outcome);
            Assert.Equal(1, effects);
        }
        finally
        {
            await executor.DrainAsync().ConfigureAwait(true);
        }
        JsonElement final = JsonSerializer.SerializeToElement(executor.Statistics);
        Assert.Equal(1, final.GetProperty("knownRequests").GetInt32());
        Assert.Equal(0, final.GetProperty("slotLimitRejections").GetInt64());
        Assert.Equal(1, final.GetProperty("knownRequestLimitRejections").GetInt64());
        Assert.Equal(1, final.GetProperty("peakPending").GetInt32());
    }

    /// <summary>毎回別のキーを持つ保存先を使い、保持境界を伴う通常の取込みで基準点を要求します。</summary>
    /// <returns>一件の変更と、過去の要求を失効させない保持境界です。</returns>
    private static async Task<RepositorySnapshot> SnapshotAsync(string root, int index)
    {
        string key = "change-" + index.ToString(CultureInfo.InvariantCulture);
        SqliteRepository source = new(Path.Combine(root, key + ".db"));
        Assert.Equal(EOutcome.Succeeded, (await source.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, key, null, NodeValue.FromObject(index))]).ConfigureAwait(false)).Outcome);
        return (await source.ExportAsync().ConfigureAwait(false)) with
        {
            HistoryBoundary = new(new Dictionary<ERetentionCategory, DateTimeOffset>(), new Dictionary<ERetentionCategory, DateTimeOffset>(), default, DateTimeOffset.UtcNow, RetirementFormat: 1),
        };
    }

    /// <summary>試行ごとに受付から排出までを完結させ、前の試行の保存待ちを持ち越しません。</summary>
    /// <returns>要求別の応答時間と保守・排出の所要時間、実際のプロセスの資源使用量です。</returns>
    private async Task MeasureAsync(string root, IDurableRepository store, string phase, Func<Task> background)
    {
        RuntimeRequestExecutor executor = new(store, "receipts:p", TimeProvider.System);
        int effects = 0, accepted = 0, rejected = 0, stopping = 0, pending = 0;
        double[] delays = new double[Requests];
        Task<ClusterResponse> Execute(ClusterRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref effects);
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(1)));
        }

        ProcessResourceSample start = ProcessResourceSample.Capture(Environment.ProcessId);
        long allocated = GC.GetTotalAllocatedBytes(true);
        Stopwatch total = Stopwatch.StartNew();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 論理プロセッサが一つでも、同期的な SQLite 呼出しで投入側の継続まで遅れないようにします。
        // 保守が終わってから要求が届いた試行は、重なりの有無を offsetMs で判別できます。
        Task<TimeSpan> concurrent = Task.Factory.StartNew(async () =>
        {
            Stopwatch timer = Stopwatch.StartNew();
            total.Restart();
            started.SetResult();
            await background().ConfigureAwait(false);
            return timer.Elapsed;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        Task? drain = null;
        TimeSpan offset, burst, drained;
        ClusterRequest? original = null;
        try
        {
            await started.Task.ConfigureAwait(false);

            // 実測した重なりを再現する投入間隔です。受付の期限や合否の基準には使いません。
            await Task.Delay(8).ConfigureAwait(false);
            using RoutingLease? held = phase is Blocked or Stopping ? await RoutingLease.AcquireAsync(Path.Combine(root, "routing.lock")).ConfigureAwait(false)
                                                                    : null;
            offset = total.Elapsed;
            for (int index = 0; index < Requests; index++)
            {
                if (phase is Stopping && index == Requests / 2)
                {
                    drain = executor.DrainAsync();
                }
                ClusterRequest request = ClusterRequest.Start("runtime.test", "p", instance, TimeSpan.FromMinutes(5), NodeValue.Null);
                original ??= request;
                long at = Stopwatch.GetTimestamp();
                ClusterResponse result = await executor.ExecuteAsync(request, Execute, true, true).ConfigureAwait(false);
                delays[index] = Stopwatch.GetElapsedTime(at).TotalMicroseconds;
                if (result.Outcome == EOutcome.Succeeded)
                {
                    accepted++;
                }
                else
                {
                    Assert.Equal(EOutcome.NotExecuted, result.Outcome);
                    if (result.Reason is StoppedReason)
                    {
                        stopping++;
                    }
                    else
                    {
                        Assert.Equal("Execution.BufferedReceiptCapacity", result.Reason);
                        rejected++;
                    }
                }
                if ((index + 1) % Group == 0)
                {
                    pending = Math.Max(pending, JsonSerializer.SerializeToElement(executor.Statistics).GetProperty("pending").GetInt32());
                    await Task.Delay(1).ConfigureAwait(false);
                }
            }
            burst = total.Elapsed - offset;
        }
        finally
        {
            await (drain ?? executor.DrainAsync()).ConfigureAwait(false);
            drained = total.Elapsed;
            await concurrent.ConfigureAwait(false);
        }
        total.Stop();
        TimeSpan maintenance = await concurrent.ConfigureAwait(false);
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        ProcessResourceSample end = ProcessResourceSample.Capture(Environment.ProcessId);
        Array.Sort(delays);
        output.WriteLine(JsonSerializer.Serialize(new
        {
            phase, accepted, rejected, stopping, pending, offsetMs = offset.TotalMilliseconds, burstMs = burst.TotalMilliseconds,
            backgroundMs = maintenance.TotalMilliseconds, drainedMs = drained.TotalMilliseconds, totalMs = total.Elapsed.TotalMilliseconds,
            p95Us = delays[(int)Math.Ceiling(0.95 * Requests) - 1],
            p99Us = delays[(int)Math.Ceiling(0.99 * Requests) - 1], allocatedBytes = bytes, writeBytes = end.WriteBytes - start.WriteBytes,
        }));

        Assert.Equal(accepted, effects);
        Assert.Equal(Requests, accepted + rejected + stopping);
        if (phase is Blocked)
        {
            Assert.Equal(512, accepted);
            Assert.Equal(Requests - 512, rejected);
        }
        if (phase is Stopping)
        {
            Assert.Equal(Requests / 2, stopping);
        }
        JsonElement status = JsonSerializer.SerializeToElement(executor.Statistics);
        Assert.Equal(rejected, status.GetProperty("slotLimitRejections").GetInt64());
        Assert.Equal(0, status.GetProperty("knownRequestLimitRejections").GetInt64());
        Assert.InRange(status.GetProperty("peakPending").GetInt32(), pending, 512);
        Assert.Equal(0, status.GetProperty("pending").GetInt32());
        Assert.Equal(0, status.GetProperty("retainedBytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("problem").ValueKind);
        Assert.Equal(EOutcome.Succeeded, (await executor.ExecuteAsync(original!, Execute, true, true).ConfigureAwait(false)).Outcome);
        Assert.Equal(accepted, effects);
    }
}
