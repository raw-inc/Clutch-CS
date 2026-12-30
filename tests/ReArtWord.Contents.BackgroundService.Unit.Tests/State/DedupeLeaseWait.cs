using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.State;

/// <summary>確保要求を再送せず、保存したキーの期限を判定する時計だけを確認します。</summary>
internal static class DedupeLeaseWait
{
    /// <summary>旧形式では日時の差から分かるのは有効期間だけです。同じ版を初めて観測した時点を起点にします。</summary>
    /// <returns>観測時の時計で、残り時間の上限に達するまでの待機です。</returns>
    internal static async Task ForObservationAsync(PeerCluster observer, IDurableRepository repository, string scope, string key, string version, TimeSpan ttl)
    {
        string address = ContractJson.Hash(new { scope, key });
        DurableEntry? entry = await repository.ReadAsync($"peer:{observer.LocalPeerId}:dedupe-observations", address).ConfigureAwait(false);
        JsonElement saved = Assert.IsType<NodeValue>(entry?.Value).Json;
        Assert.Equal(version, saved.GetProperty("Version").GetString());
        SystemBootSession origin = saved.GetProperty("Boot").Deserialize<SystemBootSession>();
        TimeSpan latest = saved.GetProperty("Latest").Deserialize<TimeSpan>();
        Assert.Equal(ttl, latest);
        await UntilAsync($"{scope}/{key} version={version} origin={origin.Id}", latest,
            () => ObservationAge(origin, SystemBootObservation.Read(), observer.AdmissionClock.Capture())).ConfigureAwait(false);
    }

    /// <summary>起動回を取得できない環境では、観測を保存した Core 実体の経過時間を使います。</summary>
    /// <returns>同じ起点から計測した経過時間です。</returns>
    internal static TimeSpan ObservationAge(SystemBootSession origin, SystemBootSession? boot, RequestClockSnapshot runtime)
    {
        SystemBootSession current = boot ?? new($"runtime:{runtime.InstanceId:N}", TimeSpan.FromTicks(runtime.ElapsedTicks));
        Assert.Equal(origin.Id, current.Id);
        return current.Uptime - origin.Uptime;
    }

    /// <summary>現行形式は確保した Core の経過時間で期限が決まります。ノードの日時や観測側の時計は使いません。</summary>
    /// <returns>元の実体で記録した期限に達するまでの待機です。</returns>
    internal static Task ForOwnerAsync(IReadOnlyDictionary<string, PeerCluster> peers, NodeValue marker, TimeSpan ttl)
    {
        JsonElement lease = marker.Json.GetProperty("dedupeLease");
        string peer = Assert.IsType<string>(lease.GetProperty("Peer").GetString());
        PeerCluster owner = peers[peer];
        Guid instance = lease.GetProperty("Instance").GetGuid();
        Assert.Equal(instance, owner.LocalInstanceId);
        long duration = lease.GetProperty("Duration").GetInt64();
        Assert.Equal(ttl.Ticks, duration);
        long end = lease.GetProperty("End").GetInt64();
        Assert.True(duration <= end);
        long start = end - duration;
        return UntilAsync($"{peer}/{instance:N}", ttl, () => TimeSpan.FromTicks(owner.AdmissionClock.Capture().ElapsedTicks - start));
    }

    /// <summary>タイマーが満了しても OS 稼働時間がまだ進んでいない場合があるため、実測値で判定します。</summary>
    /// <returns>試験用クラスタの待機上限内に、必要な時間が経過したことを確認します。</returns>
    internal static async Task UntilAsync(string source, TimeSpan required, Func<TimeSpan> readElapsed, CancellationToken cancellationToken = default)
    {
        TimeSpan elapsed = TimeSpan.Zero;
        try
        {
            await ManualSafetyFixture.WaitAsync(() =>
            {
                elapsed = readElapsed();
                return required <= elapsed;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Assert.Fail($"共有キーの期限を確認できませんでした。{source}, elapsed={elapsed}, required={required}");
        }
    }
}
