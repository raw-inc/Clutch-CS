using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>A と B が互いに接続できない間に、C が異なる時点の共有状態を受け取る順序を固定します。</summary>
public sealed class BridgeHandoffTests(ITestOutputHelper output)
{
    /// <summary>中継順を反転し、一方で合流後にも C を再起動します。</summary>
    /// <returns>両側固有の変更、候補の保持、解消前の C の再参加後の収束を検証します。</returns>
    [Theory]
    [InlineData("a", "b", false)]
    [InlineData("b", "a", true)]
    public async Task DelayedBridgeCannotRestoreAResolvedForkAsync(string first, string second, bool restart)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        FailoverCluster cluster = new(output, "abc");
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        await cluster.StartAsync("abc");
        await cluster.JoinAsync();
        FailoverState parent = await FailoverState.WriteAsync(cluster, "a", "branch", 0);
        await cluster.StopAsync("c");
        await cluster.StopAsync(first);
        await cluster.SurvivorsAsync();
        FailoverState two = await FailoverState.WriteAsync(cluster, second, "branch", 2, parent.Version);
        FailoverState right = await FailoverState.WriteAsync(cluster, second, "right", 22);
        await cluster.StopAsync(second);
        await cluster.StartAsync(first);
        await cluster.SurvivorsAsync();
        await parent.CheckAsync(cluster);
        FailoverState one = await FailoverState.WriteAsync(cluster, first, "branch", 1, parent.Version);
        FailoverState left = await FailoverState.WriteAsync(cluster, first, "left", 11);
        await cluster.StartAsync("c");
        await cluster.SurvivorsAsync();
        await left.CheckAsync(cluster);
        await one.CheckAsync(cluster);
        await cluster.StopAsync(first);
        await cluster.SurvivorsAsync();

        // 反対側の版を既に確定した Peer に接続できるのは、ここでは中継役の C だけです。
        await cluster.StartAsync(second);
        string[] expected = [one.Version, two.Version];
        await ForkAsync(cluster, expected);
        if (restart)
        {
            await cluster.StopAsync("c");
            await cluster.StartAsync("c");
            await ForkAsync(cluster, expected);
        }
        await left.CheckAsync(cluster);
        await right.CheckAsync(cluster);
        FailoverState independent = await FailoverState.WriteAsync(cluster, second, "during-conflict", 33);
        using (HistoryArchiveService history = new(cluster.Store("c")))
        {
            await history.MaintainAsync(new(), new(CheckpointEvents: 1), DateTimeOffset.UtcNow);
            Assert.NotEmpty(await history.ReadCheckpointsAsync());
        }
        await ForkAsync(cluster, expected);
        await cluster.StopAsync("c");
        await ForkAsync(cluster, expected);
        ConflictListSummary current = Assert.Single((await cluster[second].GetAsync<ConflictListPage>("conflicts.list")).Entries);
        Assert.Equal(expected.Order(StringComparer.Ordinal), current.CandidateVersions.Order(StringComparer.Ordinal));
        ConflictResolveRequest request = new(Guid.NewGuid(), current.Id, current.CandidateVersions, two.Version);
        ConflictResolveResult result = await cluster[second].PostAsync<ConflictResolveResult>("conflicts.resolve", request);
        Assert.Equal(EOutcome.Succeeded, result.Shared.Outcome);

        // C が停止中は、最後に C と同期した際の診断はまだ更新できません。
        // ここでは単独での解消を確認し、診断の解消は C が再参加して同期を終えた段階で求めます。
        await cluster.UntilAsync("local resolution", async token =>
        {
            FailoverCluster.Observation local = Assert.Single(await cluster.ObserveAsync(token).ConfigureAwait(false));
            return local.State == EPeerStatus.Ready && local.Problem is null or "Sync.Conflict"
                && (await cluster[second].GetAsync<ConflictListPage>("conflicts.list", token).ConfigureAwait(false)).Entries.Count == 0;
        });

        DurableEntry resolved = (await cluster.Store(second).ReadAsync("state:cluster", "branch"))!;
        Assert.Equal(expected.Order(StringComparer.Ordinal), resolved.MergedVersions!.Order(StringComparer.Ordinal));
        Assert.Equal(2, resolved.Value!.Json.GetInt32());

        await cluster.StartAsync("c");
        await cluster.SurvivorsAsync();
        await cluster.StartAsync(first);
        await cluster.JoinAsync();
        await FailoverState.CheckMaintenanceAsync(cluster);
        foreach (string id in cluster.Live)
        {
            Assert.Equal(ContractJson.Hash(resolved), ContractJson.Hash(await cluster.Store(id).ReadAsync("state:cluster", "branch")));
            Assert.Empty((await cluster[id].GetAsync<ConflictListPage>("conflicts.list")).Entries);
        }
        await left.CheckAsync(cluster);
        await right.CheckAsync(cluster);
        await independent.CheckAsync(cluster);
    }

    /// <summary>Peer が見えただけでは先へ進まず、競合の両候補が各保存先に届いたことを確認します。</summary>
    /// <returns>競合を保持している全稼働実体の照合です。</returns>
    private static Task ForkAsync(FailoverCluster cluster, string[] expected)
        => cluster.UntilAsync("bridge " + string.Join(',', expected), async token =>
        {
            FailoverCluster.Observation[] views = await cluster.ObserveAsync(token).ConfigureAwait(false);
            foreach (FailoverCluster.Observation view in views)
            {
                if (view.State != EPeerStatus.Degraded || view.Peers.Count(peer => peer.Status == EPeerStatus.Degraded) != views.Length)
                {
                    return false;
                }
                IReadOnlyList<DurableEntry> conflicts = await cluster.Store(view.Id).GetConflictsAsync("state:cluster", token).ConfigureAwait(false);
                if (!conflicts.Select(item => item.Version).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
                {
                    return false;
                }
            }
            return true;
        });
}
