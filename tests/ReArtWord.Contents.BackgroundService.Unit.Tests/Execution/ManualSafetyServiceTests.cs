using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.Safety;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Execution.Safety;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Execution;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;

/// <summary>稼働操作の受付順と、一時続行だけの寿命を検証します。</summary>
public sealed class ManualSafetyServiceTests(ITestOutputHelper output)
{
    /// <summary>受付処理が応答期限を超えても、元操作の照会で結果を確認します。</summary>
    /// <returns>初回の結果不明と、再実施されない一件の確定結果です。</returns>
    [Fact]
    public async Task DelayedAcceptanceIsConfirmedWithoutRepeatingTheChangeAsync()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        await fixture.StartAsync("b", requestTimeout: ManualSafetyFixture.ShortRequestTimeout).ConfigureAwait(true);
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]).ConfigureAwait(true);
        using ManualResetEventSlim release = new(false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        fixture.Safety["a"].AutomaticStopCheck = (_, _) =>
        {
            Interlocked.Increment(ref checks);
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
            return true;
        };

        fixture.Safety["b"].AutomaticStopCheck = (_, _) => true;
        ManualSafetyChange request = new(Guid.NewGuid(), "workflow", "node", false, Continued: true);
        Task<DurableReceipt> pending = fixture.Safety["b"].ChangeAsync(request, timeout.Token);
        try
        {
            await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
            DurableReceipt initial = await pending.WaitAsync(timeout.Token).ConfigureAwait(true);
            output.WriteLine(JsonSerializer.Serialize(initial));
            output.WriteLine(ManualSafetyFixture.Describe(fixture.Peers["a"]));
            output.WriteLine(ManualSafetyFixture.Describe(fixture.Peers["b"]));
            Assert.Equal(EOutcome.Unknown, initial.Outcome);
            Assert.Equal("Cluster.ResponseUnconfirmed", initial.Reason);
            Assert.Equal(request.OperationId, initial.OperationId);
            Assert.False(timeout.IsCancellationRequested);
            Assert.Empty(await fixture.Repositories["a"].ListAsync("execution:safety", timeout.Token).ConfigureAwait(true));

            // 保存先は判定が戻ってから決まります。ここでは保存完了を待たず、両側が今も相手を観測していることだけを確認します。
            await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"], cancellationToken: timeout.Token).ConfigureAwait(true);
            release.Set();
            DurableReceipt confirmed = await fixture.ConfirmAsync("b", initial, timeout.Token).ConfigureAwait(true);
            Assert.True(confirmed.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(confirmed));
            Assert.Equal(request.OperationId, confirmed.OperationId);
            Assert.Equal(1, Volatile.Read(ref checks));
            await fixture.AssertSharedSaveAsync("a", request.OperationId, cancellationToken: timeout.Token).ConfigureAwait(true);
            foreach (IDurableRepository repository in fixture.Repositories.Values)
            {
                DurableEntry operation = Assert.Single(await repository.ListAsync("execution:safety:operations", timeout.Token).ConfigureAwait(true));
                Assert.Equal(request.OperationId.ToString("N"), operation.Key);
            }
            ManualSafetyStatus current = Assert.Single(fixture.Safety["b"].Current);
            Assert.Equal(request.OperationId, current.OperationId);
            Assert.True(current.Continued, current.ContinuationReason);
        }
        finally
        {
            release.Set();
            await pending.ConfigureAwait(true);
        }
    }

    /// <summary>全Peer停止後は一時続行を再適用せず、人為停止と元受付結果を保持します。</summary>
    /// <returns>単体クラスタ全停止の寿命検証です。</returns>
    [Fact]
    public async Task WholeClusterRestartDoesNotReactivateContinuation()
    {
        ManualSafetyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync("a", true);
        ManualSafetyChange request = new(Guid.NewGuid(), "workflow", "node", false, Continued: true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", request)).Outcome);
        Assert.True(Assert.Single(fixture.Safety["a"].Current).Continued);
        await fixture.ChangeAndConfirmAsync("a", new(Guid.NewGuid(), "workflow", "manual", true));
        await fixture.StopAsync("a");
        await fixture.StartAsync("a");
        await fixture.WaitForStatesAsync("a", [("a", EPeerStatus.Ready)]);
        await fixture.Safety["a"].RefreshAsync();
        ManualSafetyStatus continued = fixture.Safety["a"].Current.Single(item => string.Equals(item.Scope, "node", StringComparison.Ordinal));
        Assert.False(continued.Continued);
        Assert.True(continued.RequestedContinued);
        Assert.Equal("safety.continuationSurvivorUnconfirmed", continued.ContinuationReason);
        Assert.True(fixture.Safety["a"].Current.Single(item => string.Equals(item.Scope, "manual", StringComparison.Ordinal)).Stopped);
        Assert.Equal(EOutcome.Succeeded, (await fixture.Safety["a"].GetOperationAsync(request.OperationId))!.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", request)).Outcome);
        Assert.False(fixture.Safety["a"].Current.Single(item => string.Equals(item.Scope, "node", StringComparison.Ordinal)).Continued);
    }

    /// <summary>配送記録だけ残った中断は操作記録照会に限定し、副作用本体を再送しません。</summary>
    /// <returns>開始不明要求の非再実行確認です。</returns>
    [Fact]
    public async Task MissingReceiptDoesNotResendOriginalMutation()
    {
        ManualSafetyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync("a", true);
        ManualSafetyChange request = new(Guid.NewGuid(), "workflow", "node", true);
        ClusterRequest command = new(request.OperationId, "safety.change", "a", fixture.Peers["a"].LocalInstanceId, DateTimeOffset.UtcNow.AddMinutes(1), NodeValue.FromObject(request));
        await fixture.Repositories["a"].ApplyBatchAsync(Guid.NewGuid(), [new DurableMutation("peer:a:safety-requests", request.OperationId.ToString("N"), null, NodeValue.FromObject(command))]);
        Assert.Equal(EOutcome.Unknown, (await fixture.Safety["a"].ChangeAsync(request)).Outcome);
        Assert.Empty(await fixture.Repositories["a"].ListAsync("execution:safety"));
        Assert.Empty(await fixture.Repositories["a"].ListAsync("receipts:a"));
        Assert.Equal(EOutcome.Unknown, (await fixture.Safety["a"].GetOperationAsync(request.OperationId))!.Outcome);
        Assert.Null(await fixture.Safety["a"].GetOperationAsync(Guid.NewGuid()));
    }

    /// <summary>別Peerの古い表示版を新操作の拒否に使わず、同ID再送では状態を戻しません。</summary>
    /// <returns>受付順と元結果の確認です。</returns>
    [Fact]
    public async Task NewOperationsUseLatestStateAndDuplicateKeepsOriginalResult()
    {
        ManualSafetyFixture fixture = new(useCoreTimings: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync("a", true);
        await fixture.StartAsync("b");
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]);
        ManualSafetyChange stop = new(Guid.NewGuid(), "workflow", "node", true);
        DurableReceipt first = await fixture.ChangeAndConfirmAsync("b", stop);
        Assert.Equal(EOutcome.Succeeded, first.Outcome);
        await fixture.AssertSharedSaveAsync("a", stop.OperationId);
        ManualSafetyChange resume = new(Guid.NewGuid(), "workflow", "node", false, "stale-ui-version", Continued: true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", resume)).Outcome);
        await fixture.AssertSharedSaveAsync("a", resume.OperationId);

        // 古い要求の再送前に、受信側の保存状態へ再開操作が届いたことを確認します。
        ManualSafetyService receiver = fixture.Safety["b"];
        using CancellationTokenSource confirmation = new(TimeSpan.FromSeconds(15));
        do
        {
            await receiver.RefreshAsync(confirmation.Token);
            if (receiver.Current.SingleOrDefault()?.OperationId == resume.OperationId)
            {
                break;
            }
            await Task.Delay(25, confirmation.Token);
        }
        while (true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("b", stop)).Outcome);
        Assert.False(Assert.Single(fixture.Safety["b"].Current).Stopped);
        Assert.False(Assert.Single(fixture.Safety["b"].Current).Continued);
        Assert.Equal(resume.OperationId, Assert.Single(fixture.Safety["b"].Current).OperationId);
        Assert.Equal(EOutcome.Failed, (await fixture.Safety["b"].ChangeAsync(stop with { Scope = "different" })).Outcome);
        ManualSafetyChange one = new(Guid.NewGuid(), "workflow", "node", true, "old");
        ManualSafetyChange two = new(Guid.NewGuid(), "workflow", "node", false, "old");
        DurableReceipt[] accepted = await Task.WhenAll(fixture.ChangeAndConfirmAsync("a", one), fixture.ChangeAndConfirmAsync("b", two));
        Assert.All(accepted, result => Assert.Equal(EOutcome.Succeeded, result.Outcome));
        foreach (DurableReceipt result in accepted)
        {
            await fixture.AssertSharedSaveAsync("a", result.OperationId);
        }
        DurableReceipt last = accepted.MaxBy(receipt => receipt.Entries[0].Value!.Json.GetProperty("Acceptance").GetProperty("Sequence").GetInt64())!;
        await fixture.Safety["a"].RefreshAsync();
        Assert.Equal(last.OperationId, Assert.Single(fixture.Safety["a"].Current).OperationId);
    }

    /// <summary>部分再起動では元の実体が残る間だけ続行し、全元の実体入替後は人為停止だけを維持します。</summary>
    /// <returns>未知条件・部分再起動・全入替の区別です。</returns>
    [Fact]
    public async Task ContinuationNeedsAnOriginalSurvivorAndNeverRestoresAfterAllInstancesChange()
    {
        ManualSafetyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await StartDegradedAsync(fixture);
        ManualSafetyChange continued = new(Guid.NewGuid(), "workflow", "node", false, Continued: true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", continued)).Outcome);
        Assert.True(Assert.Single(fixture.Safety["a"].Current).Continued);
        await fixture.AssertSharedSaveAsync("a", continued.OperationId, ["a", "b"]);
        DurableReceipt manual = await fixture.ChangeAndConfirmAsync("a", new(Guid.NewGuid(), "workflow", "manual", true));
        await fixture.AssertSharedSaveAsync("a", manual.OperationId, ["a", "b"]);
        await fixture.StopAsync("b");
        await fixture.WaitForStatesAsync("a", [("a", EPeerStatus.Ready), ("b", EPeerStatus.Unavailable), ("c", EPeerStatus.Unavailable)]);
        await fixture.StartAsync("b", policyKnown: false);
        await fixture.WaitForStatesAsync("b", [("a", EPeerStatus.Ready), ("b", EPeerStatus.Ready), ("c", EPeerStatus.Unavailable)]);
        await fixture.Safety["b"].RefreshAsync();
        ManualSafetyStatus unknown = fixture.Safety["b"].Current.Single(item => string.Equals(item.Scope, "node", StringComparison.Ordinal));
        Assert.False(unknown.Continued);
        Assert.Equal("safety.automaticStateUnknown", unknown.ContinuationReason);
        NodeSafetyGate gate = new(fixture.Peers["b"]);
        fixture.Safety["b"].AutomaticStopCheck = (workflow, scope) => gate.IsAutomaticallyStopped(ManualSafetyFixture.Node);
        await fixture.Safety["b"].RefreshAsync();
        Assert.True(fixture.Safety["b"].Current.Single(item => string.Equals(item.Scope, "node", StringComparison.Ordinal)).Continued);
        await fixture.StopAsync("a");
        await fixture.WaitForStatesAsync("b", [("a", EPeerStatus.Unavailable), ("b", EPeerStatus.Ready), ("c", EPeerStatus.Unavailable)]);
        await fixture.StartAsync("a");
        await fixture.WaitForStatesAsync("a", [("a", EPeerStatus.Ready), ("b", EPeerStatus.Ready)]);
        await fixture.Safety["a"].RefreshAsync();
        Assert.False(fixture.Safety["a"].Current.Single(item => string.Equals(item.Scope, "node", StringComparison.Ordinal)).Continued);
        Assert.True(fixture.Safety["a"].Current.Single(item => string.Equals(item.Scope, "manual", StringComparison.Ordinal)).Stopped);
    }

    /// <summary>元障害の回復で失効し、新障害の新しい続行を古い失効で消しません。</summary>
    /// <returns>元操作だけへの失効記録の確認です。</returns>
    [Fact]
    public async Task RecoveryEndsOnlyOriginalContinuationAndLaterSameScopeOperationWins()
    {
        ManualSafetyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await StartDegradedAsync(fixture);
        ManualSafetyChange old = new(Guid.NewGuid(), "workflow", "node", false, Continued: true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", old)).Outcome);
        await fixture.StartAsync("c");
        await WaitForThirdPeerAsync(fixture, EPeerStatus.Ready);
        Assert.False(Assert.Single(fixture.Safety["a"].Current).Continued);
        await fixture.StopAsync("c");
        await WaitForThirdPeerAsync(fixture, EPeerStatus.Unavailable);
        Assert.False(Assert.Single(fixture.Safety["a"].Current).Continued);
        ManualSafetyChange renewed = old with { OperationId = Guid.NewGuid() };
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", renewed)).Outcome);
        Assert.True(Assert.Single(fixture.Safety["a"].Current).Continued);
        Assert.NotNull(await fixture.Repositories["a"].ReadAsync("execution:safety-expiry", old.OperationId.ToString("N")));
        Assert.Null(await fixture.Repositories["a"].ReadAsync("execution:safety-expiry", renewed.OperationId.ToString("N")));
        await fixture.ChangeAndConfirmAsync("b", new(Guid.NewGuid(), "workflow", "node", true));
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", renewed with { OperationId = Guid.NewGuid() })).Outcome);
        Assert.False(Assert.Single(fixture.Safety["a"].Current).Stopped);
        Assert.True(Assert.Single(fixture.Safety["a"].Current).Continued);
        DurableReceipt stopped = await fixture.ChangeAndConfirmAsync("b", new(Guid.NewGuid(), "workflow", "node", true));
        Assert.Equal(EOutcome.Succeeded, stopped.Outcome);
        await fixture.AssertSharedSaveAsync("a", stopped.OperationId, ["a", "b"]);
        await fixture.Safety["a"].RefreshAsync();
        Assert.True(Assert.Single(fixture.Safety["a"].Current).Stopped);
        Assert.False(Assert.Single(fixture.Safety["a"].Current).Continued);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", new(Guid.NewGuid(), "workflow", "node", false))).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await fixture.ChangeAndConfirmAsync("a", renewed with { OperationId = Guid.NewGuid() })).Outcome);
    }

    /// <summary>二つの生存Peerと一つの実際に失われたPeerを作ります。</summary>
    /// <returns>縮退観測の完了です。</returns>
    private static async Task StartDegradedAsync(ManualSafetyFixture fixture)
    {
        await fixture.StartAsync("a", true).ConfigureAwait(false);
        await fixture.StartAsync("b").ConfigureAwait(false);
        await fixture.StartAsync("c").ConfigureAwait(false);
        await WaitForThirdPeerAsync(fixture, EPeerStatus.Ready).ConfigureAwait(false);
        await fixture.StopAsync("c").ConfigureAwait(false);
        await WaitForThirdPeerAsync(fixture, EPeerStatus.Unavailable).ConfigureAwait(false);
    }

    /// <summary>両方の保存先が同じ障害を認識してから、一時続行や失効を検証します。</summary>
    /// <returns>残る2台から見た3台目の参加状態の確認です。</returns>
    private static Task WaitForThirdPeerAsync(ManualSafetyFixture fixture, EPeerStatus status)
    {
        (string, EPeerStatus)[] expected = [("a", EPeerStatus.Ready), ("b", EPeerStatus.Ready), ("c", status)];
        return Task.WhenAll(fixture.WaitForStatesAsync("a", expected), fixture.WaitForStatesAsync("b", expected));
    }
}
