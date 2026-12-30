using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.State;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.State;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.State;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ManagementTransport;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.State;

/// <summary>共有キーの期限を、保存した版とその期限を決めた時計に対して検証します。</summary>
public sealed class DedupeLeaseTests
{
    /// <summary>前の版の観測上限に達しても、同じキーに保存し直した旧形式の値は解放しません。</summary>
    /// <returns>新しい版に対する初回の未確認と、保存内容の維持です。</returns>
    [Fact]
    public async Task ReplacingLegacyMarkerRequiresANewObservationAsync()
    {
        ManualSafetyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true);
        NodeStateStore store = new(fixture.Repositories["a"], "a");
        using StateReplication replication = new(fixture.Peers["a"], fixture.Repositories["a"], store);
        string scope = NodeStateScope.Cluster;
        const string key = "event";
        TimeSpan ttl = TimeSpan.FromMilliseconds(300);
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-1);
        NodeValue Marker(DateTimeOffset reservedAt) => NodeValue.FromObject(new { reservedAt, expiresAt = reservedAt + ttl });

        StateWriteResult initial = await store.CompareExchangeAsync(scope, key, null, Marker(old));
        Assert.True(initial.Applied);
        string version = Assert.IsType<VersionedState>(initial.Current).Version;
        Assert.Equal(EOutcome.Unknown, (await store.ReserveAsync(scope, key, ttl)).Outcome);
        await DedupeLeaseWait.ForObservationAsync(fixture.Peers["a"], fixture.Repositories["a"], scope, key, version, ttl);
        StateWriteResult changed = await store.CompareExchangeAsync(scope, key, version, Marker(old.AddMinutes(1)));
        Assert.True(changed.Applied);
        string next = Assert.IsType<VersionedState>(changed.Current).Version;
        Assert.NotEqual(version, next);
        StateWriteResult result = await store.ReserveAsync(scope, key, ttl);
        Assert.False(result.Applied);
        Assert.Equal(EOutcome.Unknown, result.Outcome);
        Assert.Equal("State.ReservationClockUnconfirmed", result.Reason);
        Assert.Equal(next, (await store.ReadAsync(scope, key))?.Version);
    }

    /// <summary>所有者の日時が前後しても、期限の1 tick 前までは有効で、期限に達した時点で失効します。</summary>
    /// <returns>実際の待機時間に依存しない期限の境界です。</returns>
    [Fact]
    public async Task OwnerExpiresTheMarkerAtTheExactElapsedDeadlineAsync()
    {
        using MediaTestFiles files = new();
        AdmissionTestClock time = new();
        SqliteRepository repository = new(Path.Combine(files.Root, "owner.db"));
        ClusterOptions options = new(Guid.NewGuid().ToString("N"), "owner", "host", "127.0.0.1", "127.255.255.255", 12345, 1, true, files.Root);
        PeerCluster owner = new(options, repository, time);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = owner.ConfigureAwait(true);
        DedupeLeaseClock leases = new(owner, repository);
        TimeSpan ttl = TimeSpan.FromSeconds(2);
        time.Advance(TimeSpan.FromMinutes(1));
        VersionedState marker = new("v1", leases.Create(Guid.NewGuid(), ttl.Ticks));
        time.Adjust(TimeSpan.FromDays(1));
        time.Advance(ttl - TimeSpan.FromTicks(1));
        Assert.False(await leases.ExpiredAsync(NodeStateScope.Cluster, "event", marker, false));
        time.Adjust(TimeSpan.FromDays(-2));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.True(await leases.ExpiredAsync(NodeStateScope.Cluster, "event", marker, false));
    }

    /// <summary>OS の起動回を取得できる場合と Core の時計を使う場合で、片方だけが進んでも早く解放しません。</summary>
    /// <returns>必要な時計が 297 ms から 300 ms に進むまでの待機です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitRequiresTheFullBoundOnTheRecordedClockAsync(bool hasBoot)
    {
        Guid instance = Guid.NewGuid();
        string originId = hasBoot ? "boot"
                                  : $"runtime:{instance:N}";
        SystemBootSession origin = new(originId, TimeSpan.FromMinutes(1));
        TimeSpan ttl = TimeSpan.FromMilliseconds(300);
        Queue<TimeSpan> samples = new([TimeSpan.FromMilliseconds(297), ttl - TimeSpan.FromTicks(1), ttl]);
        TimeSpan ReadElapsed()
        {
            TimeSpan uptime = origin.Uptime + samples.Dequeue();
            RequestClockSnapshot runtime = new(instance, uptime.Ticks);
            SystemBootSession? boot = null;
            if (hasBoot)
            {
                boot = new(origin.Id, uptime);
                runtime = new(instance, TimeSpan.FromDays(1).Ticks);
            }
            return DedupeLeaseWait.ObservationAge(origin, boot, runtime);
        }
        await DedupeLeaseWait.UntilAsync(originId, ttl, ReadElapsed);
        Assert.Empty(samples);
    }
}
