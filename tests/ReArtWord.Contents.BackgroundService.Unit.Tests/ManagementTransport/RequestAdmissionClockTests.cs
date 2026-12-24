using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ManagementTransport;

/// <summary>期限を換算しても、要求内容のハッシュ、残り時間、送信先Coreの実体IDが保たれることを検証します。</summary>
public sealed class RequestAdmissionClockTests
{
    /// <summary>遠隔実行の試験では、受付前の処理負荷で期限を消費せず、開始後は期限を進められます。</summary>
    /// <returns>送受信の期限換算と、PC の日時補正を区別して確認します。</returns>
    [Fact]
    public async Task FrozenRequestKeepsItsBudgetUntilTheTestAdvancesTimeAsync()
    {
        Cluster.RequestTestClock clock = new();
        Guid instance = Guid.NewGuid();
        RequestClockClient client = new(clock);
        RequestAdmissionClock server = new(instance, clock);
        TimeSpan lifetime = TimeSpan.FromMilliseconds(200);
        clock.Freeze();
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", instance, clock.GetUtcNow() + lifetime, NodeValue.Null);
        ClockedClusterRequest? envelope = await client.PrepareAsync(request, (_, _) =>
            Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(server.Capture()))));
        Assert.NotNull(envelope);
        ClusterRequest accepted = server.Accept(envelope);
        Assert.NotNull(accepted.Admission);
        Assert.Equal(lifetime, accepted.Admission.Remaining);
        clock.AdjustUtc(TimeSpan.FromHours(-1));
        Assert.Equal(lifetime, accepted.Admission.Remaining);
        clock.AdvanceAndResume(lifetime);
        Assert.True(accepted.Admission.IsExpired);
    }

    /// <summary>範囲外の時計応答を、算術オーバーフローではなく不正データとして拒否することを確認します。</summary>
    /// <returns>要求を送信する前に不正データを拒否することを検証するタスクです。</returns>
    [Theory]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public async Task MalformedClockCannotPrepareAnExecution(long elapsedTicks)
    {
        AdmissionTestClock clock = new();
        RequestClockClient client = new(clock);
        Guid instance = Guid.NewGuid();
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", instance, clock.GetUtcNow().AddMinutes(1), NodeValue.Null);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PrepareAsync(request, (_, _) =>
            Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(new RequestClockSnapshot(instance, elapsedTicks))))));
    }

    /// <summary>PC間の時計差に影響されず、通信待ちの時間だけ要求の残り時間が減ることを確認します。</summary>
    /// <returns>要求本文を保った期限換算を検証するタスクです。</returns>
    [Theory]
    [InlineData(-3600)]
    [InlineData(3600)]
    public async Task TransitAndWallClockChangesDoNotExtendAdmission(int offsetSeconds)
    {
        AdmissionTestClock sourceClock = new(), targetClock = new();
        targetClock.Adjust(TimeSpan.FromSeconds(offsetSeconds));
        Guid instance = Guid.NewGuid();
        RequestAdmissionClock server = new(instance, targetClock);
        RequestClockClient client = new(sourceClock);
        ClusterRequest original = new(Guid.CreateVersion7(sourceClock.GetUtcNow()), "fixture", "peer", instance, sourceClock.GetUtcNow().AddSeconds(5), NodeValue.FromObject(42));
        string fingerprint = ContractJson.Hash(original);
        Task<ClusterResponse> ProbeAsync(ClusterRequest _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequestClockSnapshot snapshot = server.Capture();
            sourceClock.Advance(TimeSpan.FromSeconds(2));
            targetClock.Advance(TimeSpan.FromSeconds(2));
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(snapshot)));
        }
        ClockedClusterRequest envelope = (await client.PrepareAsync(original, ProbeAsync))!;
        ClusterRequest accepted = server.Accept(envelope);
        Assert.Equal(fingerprint, ContractJson.Hash(accepted));
        Assert.Equal(original.ExpiresAt, accepted.ExpiresAt);
        Assert.NotNull(accepted.Admission);
        Assert.Equal(TimeSpan.FromSeconds(1), accepted.Admission.Remaining);
        targetClock.Adjust(TimeSpan.FromHours(-2));
        targetClock.Advance(TimeSpan.FromSeconds(1));
        sourceClock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(accepted.Admission.IsExpired);
        Assert.True(server.Accept(envelope).Admission!.IsExpired);
        ClockedClusterRequest repeated = (await client.PrepareAsync(original, ProbeAsync))!;
        Assert.Equal(envelope.StartByTicks, repeated.StartByTicks);
        Assert.True(server.Accept(repeated).Admission!.IsExpired);
        Assert.Equal(fingerprint, ContractJson.Hash(ContractJson.Copy(accepted)));
        RequestAdmissionClock restarted = new(Guid.NewGuid(), targetClock);
        Assert.Throws<InvalidDataException>(() => restarted.Accept(envelope));
    }

    /// <summary>照会への未応答や不正な応答を、旧形式へ切り替える理由にしないことを確認します。</summary>
    /// <returns>対応を確認できないCoreへ実行要求を送らないことを検証するタスクです。</returns>
    [Fact]
    public async Task OnlyAnExplicitUnsupportedResponseAllowsLegacyDelivery()
    {
        AdmissionTestClock clock = new();
        RequestClockClient client = new(clock);
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", Guid.NewGuid(), clock.GetUtcNow().AddMinutes(1), NodeValue.Null);
        await Assert.ThrowsAsync<IOException>(() => client.PrepareAsync(request, (_, _) => Task.FromResult(new ClusterResponse(EOutcome.Unknown))));
        Assert.Null(await client.PrepareAsync(request, (_, _) => Task.FromResult(new ClusterResponse(EOutcome.NotExecuted, Reason: "Cluster.InspectionTargetUnavailable"))));
    }

    /// <summary>送信側のUTC日時を戻しても、再送時の受付期限が延びないことを確認します。</summary>
    /// <returns>送信側の時刻補正を検証するタスクです。</returns>
    [Fact]
    public async Task SenderClockRollbackDoesNotReviveAnExpiredRequest()
    {
        AdmissionTestClock source = new(), target = new();
        Guid instance = Guid.NewGuid();
        RequestAdmissionClock server = new(instance, target);
        RequestClockClient client = new(source);
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", instance, source.GetUtcNow().AddSeconds(5), NodeValue.Null);
        Task<ClusterResponse> ProbeAsync(ClusterRequest _, CancellationToken token)
            => Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(server.Capture())));
        ClockedClusterRequest original = (await client.PrepareAsync(request, ProbeAsync))!;
        source.Advance(TimeSpan.FromSeconds(6));
        target.Advance(TimeSpan.FromSeconds(6));
        source.Adjust(TimeSpan.FromHours(-1));
        ClockedClusterRequest repeated = (await client.PrepareAsync(request, ProbeAsync))!;
        Assert.Equal(original.StartByTicks, repeated.StartByTicks);
        Assert.True(server.Accept(repeated).Admission!.IsExpired);
    }

    /// <summary>時計の進み方に小さな差があっても、送信元の残り時間を超えて受け付けません。</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void ReceiverBoundsTheBudgetWhenTheClockEstimateLeads(int leadMilliseconds, bool accepted)
    {
        AdmissionTestClock clock = new();
        Guid instance = Guid.NewGuid();
        RequestAdmissionClock server = new(instance, clock);
        DateTimeOffset now = clock.GetUtcNow();
        TimeSpan budget = TimeSpan.FromSeconds(5);
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", instance, now + budget, NodeValue.Null);
        ClockedClusterRequest envelope = new(request, instance, (budget + TimeSpan.FromMilliseconds(leadMilliseconds)).Ticks, now);
        if (accepted)
        {
            Assert.Equal(budget, server.Accept(envelope).Admission!.Remaining);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => server.Accept(envelope));
        }
    }

    /// <summary>同じ実体に同時に届く予約は時計だけを共有し、要求と受付期限は別々に保持します。</summary>
    /// <returns>最初の時計応答を受け取る前に80件を準備した結果です。</returns>
    [Fact]
    public async Task ConcurrentReservationsShareOneClockButNotTheirDeadlinesAsync()
    {
        AdmissionTestClock clock = new();
        RequestClockClient client = new(clock);
        Guid instance = Guid.NewGuid();
        int probes = 0;
        TaskCompletionSource<ClusterResponse> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ClusterResponse> InspectAsync(ClusterRequest _, CancellationToken token)
        {
            Interlocked.Increment(ref probes);
            return release.Task.WaitAsync(token);
        }
        ClusterRequest[] requests = Enumerable.Range(1, 80).Select(seconds => new ClusterRequest(Guid.NewGuid(), "fixture", "peer", instance, clock.GetUtcNow().AddSeconds(seconds), NodeValue.Null)).ToArray();
        Task<ClockedClusterRequest?>[] pending = requests.Select(request => client.PrepareAsync(request, InspectAsync)).ToArray();
        release.SetResult(new(EOutcome.Succeeded, NodeValue.FromObject(new RequestClockSnapshot(instance, 0))));
        ClockedClusterRequest?[] prepared = await Task.WhenAll(pending);
        Assert.Equal(1, probes);
        for (int index = 0; index < requests.Length; index++)
        {
            ClockedClusterRequest result = Assert.IsType<ClockedClusterRequest>(prepared[index]);
            Assert.Equal(requests[index].Id, result.Request.Id);
            Assert.Equal(TimeSpan.FromSeconds(index + 1).Ticks, result.StartByTicks);
        }
    }

    /// <summary>待機中の取り消しは他の要求に伝えず、照会元を取り消したときだけ別の要求が時計を照会します。</summary>
    /// <returns>独立した取り消しと、時計未確認時に旧形式へ切り替えないことを確認します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingOneRequestDoesNotCancelAnotherAsync(bool cancelFirst)
    {
        AdmissionTestClock clock = new();
        RequestClockClient client = new(clock);
        Guid instance = Guid.NewGuid();
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", instance, clock.GetUtcNow().AddMinutes(1), NodeValue.Null);
        using CancellationTokenSource stop = new();
        TaskCompletionSource<ClusterResponse> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        Task<ClusterResponse> InspectAsync(ClusterRequest _, CancellationToken token)
        {
            Interlocked.Increment(ref probes);
            return release.Task.WaitAsync(token);
        }
        Task<ClockedClusterRequest?> first = client.PrepareAsync(request, InspectAsync, cancelFirst ? stop.Token
                                                                                                    : CancellationToken.None);
        Task<ClockedClusterRequest?> second = client.PrepareAsync(request with { Id = Guid.NewGuid() }, InspectAsync, cancelFirst ? CancellationToken.None
                                                                                                                                  : stop.Token);
        await stop.CancelAsync();
        release.SetResult(new(EOutcome.Succeeded, NodeValue.FromObject(new RequestClockSnapshot(instance, 0))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelFirst ? first
                                                                                  : second);
        Assert.NotNull(await (cancelFirst ? second
                                          : first).ConfigureAwait(true));
        Assert.Equal(cancelFirst ? 2
                                 : 1, probes);
    }

    /// <summary>時計を確認できない間も別実体には送信でき、失敗した実体の未対応扱いを記憶しません。</summary>
    /// <returns>照会失敗の伝達と次の要求での再確認です。</returns>
    [Fact]
    public async Task FailedClockIsNotCachedOrSharedAcrossInstancesAsync()
    {
        AdmissionTestClock clock = new();
        RequestClockClient client = new(clock);
        ClusterRequest request = new(Guid.NewGuid(), "fixture", "peer", Guid.NewGuid(), clock.GetUtcNow().AddMinutes(1), NodeValue.Null);
        TaskCompletionSource<ClusterResponse> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ClockedClusterRequest?> first = client.PrepareAsync(request, (_, _) => release.Task);
        Task<ClockedClusterRequest?> second = client.PrepareAsync(request with { Id = Guid.NewGuid() }, (_, _) => release.Task);
        ClusterRequest restarted = request with { TargetInstanceId = Guid.NewGuid() };
        Task<ClusterResponse> SampleAsync(ClusterRequest probe, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(new RequestClockSnapshot(probe.TargetInstanceId, 0))));
        }
        Task<ClockedClusterRequest?> other = client.PrepareAsync(restarted, SampleAsync);
        ClockedClusterRequest? independent = await other.WaitAsync(RequestClockClient.CalibrationLifetime).ConfigureAwait(true);
        release.SetResult(new(EOutcome.Unknown));
        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.Equal(restarted.TargetInstanceId, independent!.ClockInstanceId);
        Assert.Equal(request.TargetInstanceId, (await client.PrepareAsync(request, SampleAsync).ConfigureAwait(true))!.ClockInstanceId);
    }
}
