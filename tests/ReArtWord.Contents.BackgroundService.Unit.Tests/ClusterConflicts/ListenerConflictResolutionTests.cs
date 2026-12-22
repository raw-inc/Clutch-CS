using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterConflicts;

/// <summary>分断中の担当を人が選ぶ場合も、今回の確認対象に含む実体だけを採用します。</summary>
public sealed class ListenerConflictResolutionTests
{
    /// <summary>古い実体を拒否し、現役の担当は新しい解消操作として両側に保存します。</summary>
    /// <returns>操作を再照会しても参加者を変更せず、元の結果を返すことを確認します。</returns>
    [Fact]
    public async Task ExplicitChoiceConfirmsTheCurrentInstancesOnceAsync()
    {
        using MediaTestFiles files = new();
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true);
        await fixture.StartAsync("b");
        ClusterConflictTests.ConflictRuntime left = new(fixture, "a");
        ClusterConflictTests.ConflictRuntime right = new(fixture, "b");
        await using ConfiguredAsyncDisposable leftLifetime = left.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable rightLifetime = right.ConfigureAwait(true);
        await ManualSafetyFixture.WaitAsync(() => fixture.Peers.Values.All(cluster => cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) == 2));
        PeerInfo[] members = fixture.Peers["a"].GetPeers().ToArray();
        PeerInfo active = members.Single(peer => peer.PeerId is "a");
        PeerInfo stale = members.Single(peer => peer.PeerId is "b") with { InstanceId = Guid.NewGuid() };
        string scope = SourcePcAssignments.ScopePrefix + "show";
        string key = "listen";
        foreach (PeerInfo candidate in new[] { active, stale })
        {
            SqliteRepository fork = new(Path.Combine(files.Root, candidate.PeerId + ".db"));
            SourcePcAssignment old = new(Guid.NewGuid(), "show", key, ContractJson.Hash("choice"), [candidate],
                new(candidate.LastSeen, [candidate.HostId], []), [candidate]);
            Assert.Equal(EOutcome.Succeeded, (await fork.ApplyBatchAsync(old.OperationId, [new(scope, key, null, NodeValue.FromObject(old))])).Outcome);
            foreach (IDurableRepository store in fixture.Repositories.Values)
            {
                await store.ImportAsync(await fork.ExportAsync());
            }
        }
        StateConflict conflict = Assert.Single(await left.Conflicts.GetAsync());
        Assert.Equal(2, conflict.Candidates.Count);
        string[] versions = conflict.Candidates.Select(item => item.Version).ToArray();
        string outdated = VersionFor(conflict, stale);
        ConflictResolveRequest request = new(Guid.NewGuid(), conflict.Id, versions, outdated);
        ConflictResolveResult rejected = await left.Conflicts.ResolveAsync(request);
        Assert.Equal(EOutcome.NotExecuted, rejected.Shared.Outcome);
        Assert.Equal("Conflict.SourceMembershipChanged", rejected.Shared.Reason);
        Assert.Equal(2, (await fixture.Repositories["a"].GetConflictsAsync(scope)).Count);
        request = new(Guid.NewGuid(), conflict.Id, versions, VersionFor(conflict, active));
        ConflictResolveResult applied = await left.Conflicts.ResolveAsync(request);
        Assert.Equal(EOutcome.Succeeded, applied.Shared.Outcome);
        foreach (IDurableRepository store in fixture.Repositories.Values)
        {
            DurableEntry current = Assert.IsType<DurableEntry>(await store.ReadAsync(scope, key));
            SourcePcAssignment assigned = current.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
            Assert.Equal(request.OperationId, assigned.OperationId);
            Assert.Equal(request.OperationId.ToString("N"), current.Version);
            Assert.Equal(versions.Order(StringComparer.Ordinal), current.MergedVersions);
            Assert.Equal(active.InstanceId, Assert.Single(assigned.Targets).InstanceId);
            Assert.Equal(members.Select(Identity).Order(), assigned.ConfirmedPeers.Select(Identity).Order());
            Assert.Empty(await store.GetConflictsAsync(scope));
        }
        await fixture.StopAsync("b");
        await ManualSafetyFixture.WaitAsync(() => fixture.Peers["a"].GetPeers().Any(peer => peer.PeerId is "b" && peer.Status == EPeerStatus.Unavailable));
        Assert.Equal(ContractJson.Hash(applied), ContractJson.Hash(await left.Conflicts.ResolveAsync(request)));
        DurableEntry after = Assert.IsType<DurableEntry>(await fixture.Repositories["a"].ReadAsync(scope, key));
        Assert.Equal(2, after.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!.ConfirmedPeers.Count);
    }

    /// <summary>同じ Peer 名の別実体を区別します。</summary>
    /// <returns>候補に保存された Peer と起動実体の組です。</returns>
    private static (string Peer, Guid Instance) Identity(PeerInfo peer) => (peer.PeerId, peer.InstanceId);

    /// <summary>候補の順序に依存せず、選択する実体の版を取得します。</summary>
    /// <returns>明示解消に渡す版です。</returns>
    private static string VersionFor(StateConflict conflict, PeerInfo peer)
        => conflict.Candidates.Single(item => item.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!.Targets.Single().InstanceId == peer.InstanceId).Version;
}
