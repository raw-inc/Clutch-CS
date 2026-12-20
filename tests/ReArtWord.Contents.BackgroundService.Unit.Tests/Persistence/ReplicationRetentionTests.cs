using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Causality;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>複製の最後の確認だけが届かなかった場合の保護と回収を検証します。</summary>
public sealed class ReplicationRetentionTests
{
    /// <summary>一方だけ先に履歴を整理しても、再起動後に全参加者で同じ操作の結果を確認できます。</summary>
    /// <returns>再送せず元の操作を確定し、確認を終えた後は元の保存結果を回収できることを確認します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LostAcknowledgementCanBeConfirmedAfterRetirementAsync(bool remote, bool abort)
    {
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        await JoinedAsync(fixture).ConfigureAwait(true);
        PeerInfo[] members = fixture.Peers["a"].GetPeers().ToArray();
        await fixture.StopAsync("a").ConfigureAwait(true);
        await fixture.StopAsync("b").ConfigureAwait(true);
        IDurableRepository first = fixture.Repositories["a"];
        IDurableRepository second = fixture.Repositories["b"];
        DurableReceipt pending = await PrepareAsync(first, second, members).ConfigureAwait(true);
        Guid operation = pending.OperationId;
        ReplicationJournal journal = new(first);
        if (abort)
        {
            await journal.SaveAsync(pending with { Reason = ReplicationJournal.AbortDecided }).ConfigureAwait(true);
            Assert.Equal("Persistence.Aborted", (await first.AbortPreparedAsync(operation).ConfigureAwait(true)).Reason);
            Assert.Equal("Persistence.Aborted", (await second.AbortPreparedAsync(operation).ConfigureAwait(true)).Reason);
        }
        else
        {
            Assert.Equal(EOutcome.Succeeded, (await journal.CommitAsync(pending with { Reason = ReplicationJournal.CommitDecided }).ConfigureAwait(true)).Outcome);
            Assert.Equal(EOutcome.Succeeded, (await second.CommitAsync(operation).ConfigureAwait(true)).Outcome);
        }

        IDurableRepository maintained = remote ? second
                                               : first;
        await RetireAsync(maintained).ConfigureAwait(true);
        Assert.Equal(pending.Fingerprint, (await maintained.ReadReceiptAsync(operation).ConfigureAwait(true))?.Fingerprint);
        Assert.NotNull(await maintained.ReadAsync(ReplicationHold.Scope, operation.ToString("N")).ConfigureAwait(true));
        await fixture.StartAsync("a").ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        await JoinedAsync(fixture).ConfigureAwait(true);
        DurableReceipt result = Assert.IsType<DurableReceipt>(await fixture.Peers["a"].ConfirmReplicationAsync(operation, members).ConfigureAwait(true));
        Assert.Equal(operation, result.OperationId);
        Assert.Equal(pending.Fingerprint, result.Fingerprint);
        if (abort)
        {
            Assert.Equal(EOutcome.Failed, result.Outcome);
            Assert.Equal("Persistence.Aborted", result.Reason);
            Assert.Null(await second.ReadAsync("workflow:atomic", "value").ConfigureAwait(true));
        }
        else
        {
            Assert.Equal(EOutcome.Succeeded, result.Outcome);
            Assert.Equal(operation.ToString("N"), Assert.Single(result.Entries).Version);
            Assert.Equal(42, (await second.ReadAsync("workflow:atomic", "value").ConfigureAwait(true))!.Value!.Json.GetInt32());
        }
        await ReleasedAsync(first, second, operation).ConfigureAwait(true);
        await RetireAsync(maintained).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await maintained.ReadReceiptAsync(operation).ConfigureAwait(true))?.Reason);
    }

    /// <summary>結果保存直後に通知が中断しても、再起動後に同じ対象への保護解除だけをやり直します。</summary>
    /// <returns>別の操作による上書きを戻さず、両保存先で保護を解除します。</returns>
    [Fact]
    public async Task PendingReleaseSurvivesRestartAndLaterChangesAsync()
    {
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        await JoinedAsync(fixture).ConfigureAwait(true);
        PeerInfo[] members = fixture.Peers["a"].GetPeers().ToArray();
        await fixture.StopAsync("a").ConfigureAwait(true);
        await fixture.StopAsync("b").ConfigureAwait(true);
        IDurableRepository first = fixture.Repositories["a"];
        IDurableRepository second = fixture.Repositories["b"];
        DurableReceipt pending = await PrepareAsync(first, second, members).ConfigureAwait(true);
        ReplicationJournal journal = new(first);
        DurableReceipt result = await journal.CommitAsync(pending with { Reason = ReplicationJournal.CommitDecided }).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await second.CommitAsync(pending.OperationId).ConfigureAwait(true)).Outcome);
        await journal.SaveResultAsync(result, members).ConfigureAwait(true);
        Assert.Single(await first.ListAsync(ReplicationSettlement.Scope).ConfigureAwait(true));
        Guid next = Guid.NewGuid();
        foreach (IDurableRepository store in fixture.Repositories.Values)
        {
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(next,
                [new("workflow:atomic", "value", pending.OperationId.ToString("N"), NodeValue.FromObject(77))]).ConfigureAwait(true)).Outcome);
        }
        await fixture.StartAsync("a").ConfigureAwait(true);
        await fixture.StartAsync("b").ConfigureAwait(true);
        await JoinedAsync(fixture).ConfigureAwait(true);
        await ReleasedAsync(first, second, pending.OperationId).ConfigureAwait(true);
        foreach (IDurableRepository store in fixture.Repositories.Values)
        {
            Assert.Equal(next.ToString("N"), (await store.ReadAsync("workflow:atomic", "value").ConfigureAwait(true))?.Version);
        }
    }

    /// <summary>保護中でも一致しない通知では解除せず、正しい確定通知の重複は許容します。</summary>
    /// <returns>SQLite、JSON、既定とは異なる用途別保存先で保護と回収を確認します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MatchingReleaseIsRequiredOnTheOriginalBackendAsync(bool json, bool split)
    {
        using MediaTestFiles files = new();
        EStorageBackend backend = EStorageBackend.Sqlite;
        if (json)
        {
            backend = EStorageBackend.Json;
        }
        PersistenceOptions options = new(backend);
        if (split)
        {
            EStorageBackend other = json ? EStorageBackend.Sqlite
                                         : EStorageBackend.Json;
            options = new(backend, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Runtime] = other });
        }
        IDurableRepository store = await RepositoryFactory.CreateAsync(files.Root, "b", options).ConfigureAwait(true);
        Guid operation = Guid.NewGuid();
        DurableMutation[] changes = [new("workflow:atomic", "value", null, NodeValue.FromObject(42)) { AwaitAcknowledgement = true }];
        DurableReceipt prepared = await store.PrepareAsync(operation, changes).ConfigureAwait(true);
        await RetireAsync(store).ConfigureAwait(true);
        Assert.Equal(prepared.Fingerprint, await store.ReadPreparationAsync(operation).ConfigureAwait(true));
        Assert.Null(await store.ReadReceiptAsync(operation).ConfigureAwait(true));
        Assert.False(await ReplicationHold.ReleaseAsync(store, [new(operation, prepared.Fingerprint)], false).ConfigureAwait(true));
        Assert.False(await ReplicationHold.ReleaseAsync(store, [new(operation, "different")], false).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await store.CommitAsync(operation).ConfigureAwait(true)).Outcome);
        await RetireAsync(store).ConfigureAwait(true);
        store = await RepositoryFactory.CreateAsync(files.Root, "b", options).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(operation).ConfigureAwait(true))?.Outcome);
        ReplicationRelease release = new(operation, prepared.Fingerprint);
        Assert.True(await ReplicationHold.ReleaseAsync(store, [release], false).ConfigureAwait(true));
        Assert.True(await ReplicationHold.ReleaseAsync(store, [release], false).ConfigureAwait(true));
        await RetireAsync(store).ConfigureAwait(true);
        Assert.Equal(RepositoryHistoryGuard.ExpiredReason, (await store.ReadReceiptAsync(operation).ConfigureAwait(true))?.Reason);
    }

    /// <summary>現在の値が一致するだけでは、別の操作や別の参加者の結果を確認に使えません。</summary>
    /// <returns>要求の不一致や準備だけの状態で、書き込みを再送しないことを確認します。</returns>
    [Fact]
    public async Task EqualCurrentValueDoesNotProveThisOperationAsync()
    {
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true).ConfigureAwait(true);
        IDurableRepository repository = fixture.Repositories["a"];
        DurableMutation[] changes = [new("workflow:atomic", "value", null, NodeValue.FromObject(42))];
        Guid written = Guid.NewGuid();
        DurableReceipt saved = await repository.ApplyBatchAsync(written, changes).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Outcome);
        PeerInfo[] members = fixture.Peers["a"].GetPeers().ToArray();
        DurableReceipt expected = new(Guid.NewGuid(), saved.Fingerprint, EOutcome.Unknown, [], ReplicationJournal.CommitDecided);
        Assert.Null(await ReplicationConfirmation.ReadAsync(fixture.Peers["a"], repository, expected, members).ConfigureAwait(true));
        Assert.Null(await ReplicationConfirmation.ReadAsync(fixture.Peers["a"], repository, expected with { OperationId = written, Fingerprint = "other" }, members).ConfigureAwait(true));
        Assert.Null(await ReplicationConfirmation.ReadAsync(fixture.Peers["a"], repository, expected with { OperationId = written },
            [members[0] with { HostId = "other-host" }]).ConfigureAwait(true));
        DurableMutation[] next = [changes[0] with { ExpectedVersion = written.ToString("N") }];
        DurableReceipt prepared = await repository.PrepareAsync(expected.OperationId, next).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, prepared.Outcome);
        Assert.Null(await ReplicationConfirmation.ReadAsync(fixture.Peers["a"], repository, expected with { Fingerprint = prepared.Fingerprint }, members).ConfigureAwait(true));
        Assert.Equal(prepared.Fingerprint, await repository.ReadPreparationAsync(expected.OperationId).ConfigureAwait(true));
        Assert.Equal(written.ToString("N"), (await repository.ReadAsync("workflow:atomic", "value").ConfigureAwait(true))?.Version);
    }

    /// <summary>実際に参加していた Peer の集合で、最初の保存準備までを再現します。</summary>
    /// <returns>まだ確定結果を保存していない送信元の操作です。</returns>
    private static async Task<DurableReceipt> PrepareAsync(IDurableRepository first, IDurableRepository second, PeerInfo[] members)
    {
        Guid id = Guid.NewGuid();
        DurableMutation[] mutations = [new("workflow:atomic", "value", null, NodeValue.FromObject(42))];
        DurableReceipt pending = new(id, RepositoryCausality.Fingerprint(mutations), EOutcome.Unknown, [], ReplicationJournal.Preparing);
        ReplicationStartResult start = await ReplicationStart.BeginAsync(first, id, mutations,
            [new("cluster:replication-members", id.ToString("N"), null, NodeValue.FromObject(members)),
             new("cluster:operations", id.ToString("N"), null, NodeValue.FromObject(pending))]).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, start.Initialized.Outcome);
        if (start.Prepared is null)
        {
            Assert.Equal(EOutcome.Succeeded, (await first.PrepareAsync(id, start.Mutations).ConfigureAwait(true)).Outcome);
        }
        Assert.Equal(EOutcome.Succeeded, (await second.PrepareAsync(id, start.Mutations).ConfigureAwait(true)).Outcome);
        return pending;
    }

    /// <summary>初回参加・再参加ともに、両側で現在の相手を確認します。</summary>
    /// <returns>二台が参加した状態です。</returns>
    private static Task JoinedAsync(ManualSafetyFixture fixture) => ManualSafetyFixture.WaitAsync(() =>
        fixture.Peers.Values.All(peer => peer.GetPeers().Count(item => item.Status == EPeerStatus.Ready) == 2));

    /// <summary>参加確認と同じ試験上限内で、通知元と参加先の保護解除を待ちます。</summary>
    /// <returns>両側の保護と再送待ちがすべてなくなった状態です。</returns>
    private static async Task ReleasedAsync(IDurableRepository first, IDurableRepository second, Guid operation)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        string key = operation.ToString("N");
        while (await first.ReadAsync(ReplicationSettlement.Scope, key, timeout.Token).ConfigureAwait(true) is not null
            || await first.ReadAsync(ReplicationHold.Scope, key, timeout.Token).ConfigureAwait(true) is not null
            || await second.ReadAsync(ReplicationHold.Scope, key, timeout.Token).ConfigureAwait(true) is not null)
        {
            await Task.Delay(50, timeout.Token).ConfigureAwait(true);
        }
    }

    /// <summary>壁時計は変更せず、履歴保守だけを初日・圧縮後・削除後に進めます。</summary>
    /// <returns>保守処理の完了です。</returns>
    private static async Task RetireAsync(IDurableRepository store)
    {
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (int day in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(day)).ConfigureAwait(true);
            }
        }
    }
}
