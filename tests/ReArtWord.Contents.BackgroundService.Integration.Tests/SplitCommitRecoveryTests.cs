using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Conflicts;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>多数の成功と、各保存先の確定根拠と、固定参加者全員の確認を区別します。</summary>
[Collection("Performance"), Trait("Category", "Performance")]
public sealed class SplitCommitRecoveryTests(ITestOutputHelper output)
{
    /// <summary>E が先に照合する場合と F が並行分岐を先に持ち込む場合で解消後の値を比較します。</summary>
    /// <returns>六つの独立 DB での元操作の照合と再度の再参加です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SixPeersReconcileProofWithoutReplayingTheCommitAsync(bool evidenceFirst)
        => RunAsync("abcdef", evidenceFirst, false, false);

    /// <summary>F が競合中に履歴の圧縮・期限整理を行った場合も、解消後に元の結果まで確認できることを求めます。</summary>
    /// <returns>基準点の作成だけを行う六台試験に対する保持境界の比較です。</returns>
    [Fact]
    public Task RetiringIntermediateHistoryDoesNotLoseOriginalProofAsync()
        => RunAsync("abcdef", true, false, true);

    /// <summary>長期不在の G が元の確定に必要な場合だけ、その証拠を待つことを検証します。</summary>
    /// <returns>G がいなくても進められる操作と、全員の確認を待つ元操作の区別です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyAnOriginalParticipantCanDelaySettlementAsync(bool required)
        => RunAsync("abcdefg", true, required, false);

    /// <summary>元操作の準備から再照会まで、参加し直すたびに同じ識別子と元の DB を使います。</summary>
    /// <returns>外部出力、元の結果、後続版、正常復帰後の保守を含む一連の検証です。</returns>
    private async Task RunAsync(string members, bool evidenceFirst, bool required, bool retire)
    {
        FailoverCluster cluster = new(output, members, 244);
        await using ConfiguredAsyncDisposable lifetime = cluster.ConfigureAwait(true);
        using FailoverProbe probe = new(cluster);
        await cluster.StartAsync(members).ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        await probe.InstallAsync("b").ConfigureAwait(true);
        await probe.SendAsync(await probe.OwnerAsync("b", "b").ConfigureAwait(true), "initial", "b").ConfigureAwait(true);
        FailoverState parent = await FailoverState.WriteAsync(cluster, "a", SplitCommit.Key, 0).ConfigureAwait(true);
        bool seventh = members.Contains('g', StringComparison.Ordinal);
        if (seventh && !required)
        {
            await cluster.StopAsync("g").ConfigureAwait(true);
        }
        PeerInfo[] fixedPeers = (await cluster.SurvivorsAsync().ConfigureAwait(true))[0].Peers.Where(peer => peer.Status == EPeerStatus.Ready).ToArray();
        Assert.Equal(6 + Convert.ToInt32(required), fixedPeers.Length);
        SplitCommit operation = new(cluster, fixedPeers);
        foreach (string peer in cluster.Live.Reverse().ToArray())
        {
            await cluster.StopAsync(peer).ConfigureAwait(true);
        }
        await operation.PrepareAsync(parent.Version).ConfigureAwait(true);
        RepositorySnapshot stale = await cluster.Store("f").ExportAsync().ConfigureAwait(true);
        if (seventh)
        {
            IDurableRepository absent = cluster.Store("g");
            Assert.Equal(required, await absent.HasPendingWriteAsync(SplitCommit.Scope, SplitCommit.Key).ConfigureAwait(true));
            await HistoryRetentionFixture.MaintainAsync(absent).ConfigureAwait(true);
            Assert.Equal(required, await absent.HasPendingWriteAsync(SplitCommit.Scope, SplitCommit.Key).ConfigureAwait(true));
        }
        await cluster.StartAsync("abcd").ConfigureAwait(true);
        await cluster.JoinAsync(waitingForConfirmation: true).ConfigureAwait(true);
        await operation.AssertUnconfirmedAsync().ConfigureAwait(true);
        await RejoinAsync(cluster, operation, evidenceFirst).ConfigureAwait(true);
        await operation.AssertUnconfirmedAsync().ConfigureAwait(true);
        await operation.RecordAsync("rejoined").ConfigureAwait(true);
        await PreserveForkAsync(cluster, operation, retire).ConfigureAwait(true);
        await operation.RecordAsync("maintained").ConfigureAwait(true);
        string version = await ResolveAsync(cluster, operation, required).ConfigureAwait(true);
        if (required)
        {
            await operation.CheckDecisionAsync(EOutcome.Unknown).ConfigureAwait(true);
            await probe.SendAsync(await probe.OwnerAsync("b", "b", waitingForConfirmation: true).ConfigureAwait(true), "without-g", "b").ConfigureAwait(true);
            await cluster.StartAsync("g").ConfigureAwait(true);
            await cluster.JoinAsync().ConfigureAwait(true);
        }
        await operation.VerifyAsync(version).ConfigureAwait(true);
        if (seventh && !required)
        {
            await cluster.StartAsync("g").ConfigureAwait(true);
            await cluster.JoinAsync().ConfigureAwait(true);
        }

        // 後発の同期に解消前の両候補と結果不明が含まれていても、元の確定を覆しません。
        await cluster.StopAsync("f").ConfigureAwait(true);
        Assert.True(await cluster.Store("f").ImportAsync(stale).ConfigureAwait(true));
        await cluster.StartAsync("f").ConfigureAwait(true);
        await cluster.JoinAsync().ConfigureAwait(true);
        await operation.VerifyAsync(version).ConfigureAwait(true);
        await FailoverState.CheckMaintenanceAsync(cluster).ConfigureAwait(true);
        await probe.SendAsync(await probe.OwnerAsync("b", "b").ConfigureAwait(true), "final", "b").ConfigureAwait(true);
        await probe.VerifyAsync().ConfigureAwait(true);
        await operation.RecordAsync("settled").ConfigureAwait(true);
    }

    /// <summary>F を先に戻すときは、その分岐の転送前に E へ元の成功だけを渡す順序を作ります。</summary>
    /// <returns>F の未確認を解消せずに、証明の揃った E だけが前進したことの確認です。</returns>
    private static async Task RejoinAsync(FailoverCluster cluster, SplitCommit operation, bool evidenceFirst)
    {
        if (!evidenceFirst)
        {
            await cluster.StartAsync("f").ConfigureAwait(false);
            await WaitForForkAsync(cluster).ConfigureAwait(false);
            await operation.AssertUnconfirmedAsync().ConfigureAwait(false);
            RepositorySnapshot proof = await cluster.Store("a").ExportAsync().ConfigureAwait(false);
            PersistenceOperationOwner owner = Assert.Single(proof.OperationOwners!, item => item.OperationId == operation.Operation);
            Assert.True(await cluster.Store("e").ImportAsync(new([], [operation.Original], [owner])).ConfigureAwait(false));
        }
        await cluster.StartAsync("e").ConfigureAwait(false);
        await cluster.UntilAsync("proof e", async token =>
            (await cluster.Store("e").ReadReceiptAsync(operation.Operation, token).ConfigureAwait(false))?.Outcome == EOutcome.Succeeded).ConfigureAwait(false);
        if (evidenceFirst)
        {
            await cluster.JoinAsync(waitingForConfirmation: true).ConfigureAwait(false);
            Assert.Equal(operation.Successor, (await cluster.Store("e").ReadAsync(SplitCommit.Scope, SplitCommit.Key).ConfigureAwait(false))!.Version);
            await operation.AssertUnconfirmedAsync().ConfigureAwait(false);
            await cluster.StartAsync("f").ConfigureAwait(false);
        }
        await WaitForForkAsync(cluster).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, (await cluster.Store("e").ReadReceiptAsync(operation.Operation).ConfigureAwait(false))?.Outcome);
    }

    /// <summary>全員に候補が到達してから解消を試み、単独状態での上書きを防ぎます。</summary>
    /// <returns>実体と全候補が共通になった制限状態です。</returns>
    private static Task WaitForForkAsync(FailoverCluster cluster) => cluster.UntilAsync("fork", async token =>
    {
        FailoverCluster.Observation[] views = await cluster.ObserveAsync(token).ConfigureAwait(false);
        if (views.Any(view => view.State != EPeerStatus.Degraded || view.Peers.Count(peer => peer.Status == EPeerStatus.Degraded) != views.Length))
        {
            return false;
        }
        string[][] candidates = await Task.WhenAll(cluster.Live.Select(async id =>
            (await cluster.Store(id).GetConflictsAsync(SplitCommit.Scope, token).ConfigureAwait(false)).Select(entry => entry.Version).Order(StringComparer.Ordinal).ToArray())).ConfigureAwait(false);
        return candidates.All(entries => entries.Length == 2 && entries.SequenceEqual(candidates[0]));
    });

    /// <summary>未確認中の別キーの反映と基準点の作成によって、候補や確定根拠が消えないことを確認します。</summary>
    /// <returns>保持期間を超えた後も未確認のまま保護された元操作です。</returns>
    private static async Task PreserveForkAsync(FailoverCluster cluster, SplitCommit operation, bool retire)
    {
        await FailoverState.WriteAsync(cluster, "a", "unrelated", 1).ConfigureAwait(false);
        IDurableRepository store = cluster.Store("f");
        using HistoryArchiveService history = new(store);
        await history.MaintainAsync(new(), new(CheckpointEvents: 1), DateTimeOffset.UtcNow).ConfigureAwait(false);
        Assert.NotEmpty(await history.ReadCheckpointsAsync().ConfigureAwait(false));
        if (retire)
        {
            await HistoryRetentionFixture.MaintainAsync(store).ConfigureAwait(false);
        }
        await operation.AssertUnconfirmedAsync().ConfigureAwait(false);
        await WaitForForkAsync(cluster).ConfigureAwait(false);
    }

    /// <summary>候補を列挙し直し、E の後続版を正規の管理 API で選択します。</summary>
    /// <returns>解消によって作られた新しい版です。</returns>
    private static async Task<string> ResolveAsync(FailoverCluster cluster, SplitCommit operation, bool required)
    {
        ConflictListSummary fork = Assert.Single((await cluster["a"].GetAsync<ConflictListPage>("conflicts.list").ConfigureAwait(false)).Entries);
        Assert.Contains(operation.Successor, fork.CandidateVersions);
        Assert.Contains(operation.Fork, fork.CandidateVersions);
        ConflictResolveRequest request = new(Guid.NewGuid(), fork.Id, fork.CandidateVersions, operation.Successor);
        ConflictResolveResult resolved = await cluster["a"].PostAsync<ConflictResolveResult>("conflicts.resolve", request).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, resolved.Shared.Outcome);

        // 現在の競合が消えても、元操作だけが未確認で残る場合があります。時間切れでも両者を区別します。
        try
        {
            await cluster.JoinAsync(waitingForConfirmation: required).ConfigureAwait(false);
        }
        finally
        {
            await operation.RecordAsync("resolved").ConfigureAwait(false);
        }
        DurableEntry current = (await cluster.Store("a").ReadAsync(SplitCommit.Scope, SplitCommit.Key).ConfigureAwait(false))!;
        Assert.Equal(fork.CandidateVersions.Order(StringComparer.Ordinal), current.MergedVersions!.Order(StringComparer.Ordinal));
        return current.Version;
    }
}
