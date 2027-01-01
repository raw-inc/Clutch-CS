using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>引継ぎ後の変更を元の担当へ渡す前に、引継ぎ先も停止する順序を固定します。</summary>
public sealed class CoordinatorHandoffTests(ITestOutputHelper output)
{
    /// <summary>全停止後に古い A を戻す場合と、B の変更を知る C が生き残る場合を比較します。</summary>
    /// <returns>再参加した全員が同じ変更を確認し、次の交代でも新しい入力だけを処理できることを検証します。</returns>
    [Theory]
    [InlineData("ab", "b", "a")]
    [InlineData("abc", "b", "a")]
    [InlineData("abc", "bc", "c")]
    public async Task SuccessorStopsBeforeTheOriginalCoordinatorReturnsAsync(string members, string survivors, string writer)
    {
        ArgumentNullException.ThrowIfNull(members);
        FailoverCluster cluster = new(output, members);
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverProbe probe = new(cluster);
        await cluster.StartAsync(members);
        await cluster.JoinAsync();
        await probe.InstallAsync(members);
        SourceExecutionInfo initial = await probe.OwnerAsync("a", members);
        FailoverState baseline = await FailoverState.WriteAsync(cluster, "a", "baseline", 0);
        await probe.SendAsync(initial, "initial", "a");

        bool absentWitness = members.Contains('c', StringComparison.Ordinal) && survivors is "b";
        if (absentWitness)
        {
            await cluster.StopAsync("c");
        }
        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        SourceExecutionInfo second = await probe.OwnerAsync("b", survivors);
        await probe.SendAsync(second, "same", "b");
        FailoverState during = await FailoverState.WriteAsync(cluster, "b", "handoff", 1);
        await StableAsync(cluster, second);
        await probe.SendAsync(second, "same", "b");
        Assert.Null(await cluster.Store("a").ReadAsync("state:cluster", during.Target.Key));
        await cluster.StopAsync("b");

        bool outage = survivors is "b";
        if (outage)
        {
            Assert.Empty(cluster.Live);
            await cluster.StartAsync("a");
            await cluster.SurvivorsAsync();
            Assert.Null(await cluster.Store("a").ReadReceiptAsync(Guid.Parse(during.Version)));
        }
        else
        {
            Assert.Equal("c", Assert.Single(cluster.Live));
            await cluster.SurvivorsAsync();
            await during.CheckAsync(cluster);
        }
        await baseline.CheckAsync(cluster);
        SourceExecutionInfo alone = await probe.OwnerAsync(writer, writer);
        await probe.SendAsync(alone, "alone", writer);
        FailoverState independent = await FailoverState.WriteAsync(cluster, writer, "independent", 2);
        Assert.Null(await cluster.Store("b").ReadAsync("state:cluster", independent.Target.Key));
        if (absentWitness)
        {
            // C は B の変更前から停止していました。A・C だけの合意を B の操作の確認には使えません。
            await cluster.StartAsync("c");
            await cluster.SurvivorsAsync();
            await independent.CheckAsync(cluster);
            foreach (string id in cluster.Live)
            {
                Assert.Null(await cluster.Store(id).ReadReceiptAsync(Guid.Parse(during.Version)));
                Assert.Null(await cluster.Store(id).ReadAsync("cluster:operations", during.Version));
                Assert.Null(await cluster.Store(id).ReadAsync("state:cluster", during.Target.Key));
            }
            await probe.SendAsync(await probe.OwnerAsync("a", "ac"), "without-proof", "a");
        }
        else if (!outage)
        {
            await cluster.StartAsync("a");
            await cluster.SurvivorsAsync();
            await during.CheckAsync(cluster);
            await independent.CheckAsync(cluster);
            await probe.SendAsync(await probe.OwnerAsync("a", "ac"), "without-b", "a");
        }
        await cluster.StartAsync("b");
        await cluster.JoinAsync();
        SourceExecutionInfo joined = await probe.OwnerAsync("a", members);
        await baseline.CheckAsync(cluster);
        await during.CheckAsync(cluster);
        await independent.CheckAsync(cluster);
        await probe.SendAsync(joined, "rejoined", "a");
        await FailoverState.WriteAsync(cluster, "a", "after", 3);
        await FailoverState.CheckMaintenanceAsync(cluster);
        await StableAsync(cluster, joined);
        await probe.SendAsync(joined, "after-maintenance", "a");

        await cluster.StopAsync("a");
        await cluster.SurvivorsAsync();
        await probe.SendAsync(await probe.OwnerAsync("b", members[1..]), "next-handoff", "b");
        await cluster.StartAsync("a");
        await cluster.JoinAsync();
        await during.CheckAsync(cluster);
        await independent.CheckAsync(cluster);
        await probe.SendAsync(await probe.OwnerAsync("a", members), "final", "a");
        await probe.VerifyAsync();
    }

    /// <summary>二つの生存通知周期をまたいで参加実体、選出、待受セッションを再照合します。</summary>
    /// <returns>待ち時間の経過ではなく、区間内の全観測で成立したことを確認します。</returns>
    private static async Task StableAsync(FailoverCluster cluster, SourceExecutionInfo expected)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            FailoverCluster.Observation[] views = await cluster.ObserveAsync().ConfigureAwait(false);
            Assert.All(views, view => Assert.True(cluster.Ready(view)));
            Assert.Equal(expected.Id, Assert.Single(views.SelectMany(view => view.Listening), item => string.Equals(item.NodeId, expected.NodeId, StringComparison.Ordinal)).Id);
            if (pass < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
    }
}
