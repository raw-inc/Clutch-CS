using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>異なるCoreでワークフローを実行しても、同じ共有キーの有効期間を引き継ぐことを確認します。</summary>
public sealed class SharedDedupeProcessTests
{
    /// <summary>確保したCoreを停止し、残るCoreが同じ保存版の上限を確認した後に再取得します。</summary>
    /// <returns>実プロセス間の重複抑止と、担当喪失後の有限な回復を確認します。</returns>
    [Fact]
    public async Task RemainingCoreReusesKeyAfterProvingTheOriginalTtl()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, priority: 900), second = new(cluster, "b", port, false, priority: 100);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await first.StartAsync(timeout.Token).ConfigureAwait(true);
        await second.StartAsync(timeout.Token).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token => await RecognizesOwnerAsync(first, token).ConfigureAwait(false)
            && await RecognizesOwnerAsync(second, token).ConfigureAwait(false), timeout.Token).ConfigureAwait(true);
        TimeSpan ttl = TimeSpan.FromSeconds(4);
        NodeResult initial = await ReserveAsync(first, ttl, timeout.Token).ConfigureAwait(true);
        Assert.Equal("success", initial.Route);
        string version = Assert.IsType<string>(initial.Outputs["version"].GetString());
        NodeResult duplicate = await ReserveAsync(second, ttl, timeout.Token).ConfigureAwait(true);
        Assert.Equal("duplicate", duplicate.Route);
        Assert.Equal(version, duplicate.Outputs["version"].GetString());
        await first.StopAsync(timeout.Token).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token => string.Equals((await second.GetAsync<JsonElement>("status", token).ConfigureAwait(true)).GetProperty("coordinator").GetString(), "b", StringComparison.Ordinal), timeout.Token).ConfigureAwait(true);
        NodeResult uncertain = await ReserveAsync(second, ttl, timeout.Token).ConfigureAwait(true);
        Assert.Equal("state.dedupe.unconfirmed", uncertain.ReasonCode);
        Assert.Equal(EOutcome.Unknown, uncertain.Outcome);
        await WaitForObservationAsync(ttl, timeout.Token).ConfigureAwait(true);
        NodeResult renewed = await ReserveAsync(second, ttl, timeout.Token).ConfigureAwait(true);
        Assert.Equal("success", renewed.Route);
        string next = Assert.IsType<string>(renewed.Outputs["version"].GetString());
        Assert.NotEqual(version, next);
        NodeResult repeated = await ReserveAsync(second, ttl, timeout.Token).ConfigureAwait(true);
        Assert.Equal("duplicate", repeated.Route);
        Assert.Equal(next, repeated.Outputs["version"].GetString());
    }

    /// <summary>一方だけが参加を認識した時点で確保せず、両側で初回の担当が決まるまで待ちます。</summary>
    /// <returns>2台が参加し、停止予定の a が担当になっていれば true です。</returns>
    private static async Task<bool> RecognizesOwnerAsync(CorePeer peer, CancellationToken cancellationToken)
    {
        JsonElement status = await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false);
        return status.GetProperty("coordinator").GetString() is "a"
            && status.GetProperty("peers").EnumerateArray().Count(item => item.GetProperty("status").GetString() is "ready") == 2;
    }

    /// <summary>残った Core から未確認の応答が届いた時点では、既にその版の観測が始まっています。</summary>
    /// <returns>確保要求を再送せず、応答の受信から元の有効期間が過ぎるまで待ちます。</returns>
    private static async Task WaitForObservationAsync(TimeSpan ttl, CancellationToken cancellationToken)
    {
        // 起動回を取得できない Core はプロセスの経過時間を使います。Windows の OS 稼働時間は
        // それより遅く更新されることがあるため、同じ PC の両方の時計で期限の到達を確認します。
        long started = TimeProvider.System.GetTimestamp();
        long bootStart = OperatingSystem.IsWindows() ? WindowsUptime.Milliseconds
                                                     : 0;
        TimeSpan elapsed = TimeSpan.Zero;
        try
        {
            await CorePeer.WaitAsync(_ =>
            {
                elapsed = TimeProvider.System.GetElapsedTime(started);
                if (OperatingSystem.IsWindows())
                {
                    TimeSpan uptime = TimeSpan.FromMilliseconds(WindowsUptime.Milliseconds - bootStart);
                    if (uptime < elapsed)
                    {
                        elapsed = uptime;
                    }
                }
                return Task.FromResult(ttl <= elapsed);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"引き継いだキーの期限を確認できませんでした。elapsed={elapsed}, required={ttl}");
        }
    }

    /// <summary>対象Coreで通常のノード実行を行います。照会ごとに別のWF入力を使用します。</summary>
    /// <returns>既存キーとの重複または新しい確保の結果です。</returns>
    private static async Task<NodeResult> ReserveAsync(CorePeer peer, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        JsonElement state = await peer.GetAsync<JsonElement>("status", cancellationToken).ConfigureAwait(false);
        string peerId = state.GetProperty("peerId").GetString()!;
        Guid operation = Guid.NewGuid();
        NodeDefinition node = new("event", "state.dedupe", JsonSerializer.SerializeToElement(new { scope = "workflow", key = "event", ttlMilliseconds = ttl.TotalMilliseconds }),
            Target: new(EExecutionScope.One, [peerId]));
        RemoteExecutionRequest request = new(operation, operation, "dedupe", "rev", node, new Dictionary<string, NodeValue> { ["value"] = NodeValue.FromObject(42) },
            peerId, state.GetProperty("instanceId").GetGuid(), DateTimeOffset.UtcNow.AddSeconds(20));
        return await peer.PostAsync<NodeResult>("nodes.execute", request, cancellationToken).ConfigureAwait(false);
    }
}
