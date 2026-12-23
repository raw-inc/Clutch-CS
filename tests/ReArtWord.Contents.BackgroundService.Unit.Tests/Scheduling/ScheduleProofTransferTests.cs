using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Synchronization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Recovery;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Scheduling;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling.ScheduleHistoryTests;
using static ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling.ScheduleRetentionTests;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling;

/// <summary>元の担当が停止してから初めて位置を照合する Peer への引き継ぎを検証します。</summary>
public sealed class ScheduleProofTransferTests
{
    /// <summary>後発の担当だけで次回を受け付け、元の担当が復帰しても前の回は受け付けません。</summary>
    /// <returns>両方の Peer で同じ進行位置と未配送の一件を確認します。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(32)]
    public Task NewOwnerCanAdvanceBeforeOriginalOwnerReturnsAsync(int days) => VerifyHandoffAsync(days, false);

    /// <summary>元の担当が古い位置で単独復旧した後に、次の回を確定済みの担当が戻ります。</summary>
    /// <returns>通信再開後に新しい位置を引き継ぎ、確定済みの回を受け付けないことの確認です。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(32)]
    public Task OriginalOwnerRecoversAloneBeforeRejoiningAsync(int days) => VerifyHandoffAsync(days, true);

    /// <summary>初回の引継ぎと元の担当への引継ぎを、同じ受付位置と入力で検証します。</summary>
    /// <returns>通常の復帰と単独復旧後の再参加の検証です。</returns>
    private static async Task VerifyHandoffAsync(int days, bool recoverAlone)
    {
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        ScheduleCursor advanced = await CompleteFirstAsync(fixture.Peers["a"], fixture.Repositories["a"]).ConfigureAwait(true);
        await MaintainAsync(fixture.Repositories["a"], days).ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        RemoteExecutionRequest source = Source(fixture.Peers["b"]);
        string scope = ScheduleCursorStore.ScopePrefix + source.WorkflowId;
        await ManualSafetyFixture.WaitForTransferAsync(fixture.Peers["a"], fixture.Peers["b"], fixture.Repositories["b"],
            (scope, advanced.Key, Assert.IsType<string>(advanced.Version))).ConfigureAwait(true);
        await fixture.StopAsync("a").ConfigureAwait(true);
        await fixture.WaitForStatesAsync("b", [("a", EPeerStatus.Unavailable), ("b", EPeerStatus.Ready)]).ConfigureAwait(true);

        ScheduleCursorStore owner = new(fixture.Peers["b"], fixture.Repositories["b"]);
        using ScheduledInputStore inputs = owner.Inputs;
        ScheduleCursor previous = await owner.ReadAsync(source, "interval", DateTimeOffset.UtcNow).ConfigureAwait(true);
        Assert.Equal(advanced, previous);
        ScheduleInputSnapshot next = Input(source, previous.Key);
        next = next with { Schedule = next.Schedule with { ScheduledAt = next.Schedule.ScheduledAt.AddSeconds(1) } };
        ScheduleCursor current = await owner.AdvanceAsync(source, previous, next).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, current.Outcome);
        Assert.Equal(2, current.Count);
        Assert.Equal(advanced.Anchor, current.Anchor);

        if (recoverAlone)
        {
            await fixture.StopAsync("b").ConfigureAwait(true);
        }
        await fixture.StartAsync("a").ConfigureAwait(true);
        if (recoverAlone)
        {
            await fixture.WaitForStatesAsync("a", [("a", EPeerStatus.Ready), ("b", EPeerStatus.Unavailable)]).ConfigureAwait(true);
            Assert.Equal(advanced.Version, (await fixture.Repositories["a"].ReadAsync(scope, advanced.Key).ConfigureAwait(true))?.Version);
            await fixture.StartAsync("b").ConfigureAwait(true);
        }

        // 受付位置の ReadAsync 自体が期限切れの記録を更新するため、同期を待つ間は呼びません。
        await ManualSafetyFixture.WaitForTransferAsync(fixture.Peers["b"], fixture.Peers["a"], fixture.Repositories["a"],
            (scope, current.Key, Assert.IsType<string>(current.Version))).ConfigureAwait(true);
        ScheduleCursorStore returned = new(fixture.Peers["a"], fixture.Repositories["a"]);
        using ScheduledInputStore restored = returned.Inputs;
        RemoteExecutionRequest original = Source(fixture.Peers["a"]);
        Assert.Equal(current, await returned.ReadAsync(original, "interval", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Equal(EOutcome.NotExecuted, (await returned.AdvanceAsync(original, current, Input(original, current.Key)).ConfigureAwait(true)).Outcome);
        Assert.Single((await restored.IndexAsync(false).ConfigureAwait(true)).Index.Entries);
        Assert.NotNull(await restored.ReadAsync(next.Id, false).ConfigureAwait(true));
    }

    /// <summary>圧縮前に元の担当が停止しても、後から取得する入力本文を待たずに確定位置を確認できます。</summary>
    /// <returns>受付位置は確定済みですが、元の操作結果は未取得のままです。</returns>
    [Fact]
    public async Task StagedTransferConfirmsProgressWithoutCompletedInputAsync()
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, false);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursor completed = await CompleteFirstAsync(peer, store).ConfigureAwait(true);
        RepositorySnapshot snapshot = await RecoveryRepository.Create(store)!.ReadAsync("original", DateTimeOffset.UtcNow.AddMinutes(2)).ConfigureAwait(true);
        await peer.StopAsync().ConfigureAwait(true);

        using MediaTestFiles destination = new();
        IDurableRepository copy = Repository(destination.Root, false);
        PeerCluster other = CreatePeer(copy, destination.Root);
        await using ConfiguredAsyncDisposable otherLifetime = other.ConfigureAwait(true);
        await other.StartAsync().ConfigureAwait(true);
        Assert.True(await copy.ImportAsync(snapshot).ConfigureAwait(true));
        ScheduleCursorStore schedules = new(other, copy);
        using ScheduledInputStore inputs = schedules.Inputs;
        Assert.Equal(completed, await schedules.ReadAsync(Source(other), "interval", DateTimeOffset.UtcNow).ConfigureAwait(true));
        Assert.Equal(RecoveryRecordLedger.PendingReason, (await copy.ReadReceiptAsync(Guid.Parse(completed.Version!)).ConfigureAwait(true))?.Reason);
    }

    /// <summary>同じ保存版でも確定情報の追加が差分になり、別の位置や版の情報は受理されないことを確認します。</summary>
    /// <returns>圧縮・期限削除の各段階での差分と、受信側の照合結果です。</returns>
    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 32)]
    [InlineData(true, 32)]
    public async Task OnlyProofForTheReceivedCursorIsAcceptedAsync(bool json, int days)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursor cursor = await CompleteFirstAsync(peer, store).ConfigureAwait(true);
        await MaintainAsync(store, days).ConfigureAwait(true);
        RepositorySnapshot snapshot = await store.ExportAsync().ConfigureAwait(true);
        ScheduleCursorProof proof = Assert.Single(snapshot.ScheduleProofs!);
        Assert.Equal(cursor.Version, proof.Version);
        DurableEntry entry = Assert.Single(snapshot.Entries, row => string.Equals(row.Scope, proof.Scope, StringComparison.Ordinal)
            && string.Equals(row.Key, proof.Key, StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Receipts, receipt => receipt.OperationId == proof.OperationId);
        RepositorySnapshot without = snapshot with { ScheduleProofs = null };
        RepositorySnapshot delta = SyncInventory.Difference(snapshot, SyncInventory.Describe(snapshot), SyncInventory.Describe(without));
        Assert.Equal(proof, Assert.Single(delta.ScheduleProofs!));
        Assert.Contains(entry, delta.Entries);

        using MediaTestFiles destination = new();
        IDurableRepository copy = Repository(destination.Root, json);
        Assert.True(await copy.ImportAsync(without).ConfigureAwait(true));
        foreach (ScheduleCursorProof other in new[] { proof with { Key = "other" }, proof with { Version = "other" },
            proof with { OperationId = Guid.NewGuid() }, proof with { ValueHash = "other" } })
        {
            await copy.ImportAsync(delta with { ScheduleProofs = [other] }).ConfigureAwait(true);
            Assert.Null(await ScheduleCursorEvidence.MatchesAsync(copy, entry, proof.OperationId).ConfigureAwait(true));
        }
        await copy.ImportAsync(delta).ConfigureAwait(true);
        Assert.True(await ScheduleCursorEvidence.MatchesAsync(Repository(destination.Root, json), entry, proof.OperationId).ConfigureAwait(true));
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await copy.ReadReceiptAsync(proof.OperationId).ConfigureAwait(true))?.Reason);
    }

    /// <summary>保存先の成功と操作元の結果不明を区別し、後発の Peer に誤った確定情報を渡しません。</summary>
    /// <returns>圧縮・期限削除を経ても、複製の結果不明を成功に読み替えていないことを確認します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalWriteDoesNotOverrideUnconfirmedReplicationAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Repository(files.Root, json);
        PeerCluster peer = CreatePeer(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ScheduleCursor cursor = await CompleteFirstAsync(peer, store).ConfigureAwait(true);
        Guid operation = Guid.Parse(cursor.Version!);
        DurableEntry journal = Assert.IsType<DurableEntry>(await store.ReadAsync("cluster:operations", cursor.Version!).ConfigureAwait(true));
        DurableReceipt pending = new(operation, string.Empty, EOutcome.Unknown, [], "Replication.CommitDecided");
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(),
            [new(journal.Scope, journal.Key, journal.Version, NodeValue.FromObject(pending))]).ConfigureAwait(true)).Outcome);
        await MaintainAsync(store).ConfigureAwait(true);
        Assert.Null((await store.ExportAsync().ConfigureAwait(true)).ScheduleProofs);
    }

    /// <summary>位置と入力をまとめて保存し、入力の処理を完了させて圧縮できる状態にします。</summary>
    /// <returns>初回の確定位置です。</returns>
    private static async Task<ScheduleCursor> CompleteFirstAsync(PeerCluster peer, IDurableRepository store)
    {
        ScheduleCursorStore schedules = new(peer, store);
        using ScheduledInputStore inputs = schedules.Inputs;
        RemoteExecutionRequest source = Source(peer);
        ScheduleCursor initial = await schedules.ReadAsync(source, "interval", DateTimeOffset.UnixEpoch).ConfigureAwait(true);
        ScheduleInputSnapshot input = Input(source, initial.Key);
        ScheduleCursor advanced = await schedules.AdvanceAsync(source, initial, input).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, advanced.Outcome);
        Assert.NotNull(await inputs.ChangeAsync(input.Id, false, current => current with { DispatchPermitted = true }).ConfigureAwait(true));
        Assert.NotNull(await inputs.ChangeAsync(input.Id, false, current => current with { Outcome = EOutcome.Succeeded }).ConfigureAwait(true));
        return advanced;
    }
}
