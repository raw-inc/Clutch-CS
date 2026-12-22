using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Recovery;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>準備後の分岐を双方に残し、明示解消後に保存済みの元操作を照合します。</summary>
public sealed class RoutedCommitRecoveryTests
{
    private static readonly int[] maintenanceDays = [0, 9, 32];

    /// <summary>実行担当、設定、共有状態、スケジュール、定義、ファイル予約で同じ手順を試します。</summary>
    /// <returns>保存媒体と対象の共有範囲です。</returns>
    public static IEnumerable<object[]> Cases()
    {
        foreach (EStorageBackend backend in new[] { EStorageBackend.Sqlite, EStorageBackend.Json })
        {
            foreach (string scope in new[] { "execution:source-pcs:workflow-test", "workflow:test", "state:cluster", "execution:schedules:test", "workflows", "file:reservations:slots" })
            {
                yield return [backend, scope];
            }
        }
    }

    /// <summary>確認待ちの変更から複数の版が進んでも、現在版と元操作を結ぶ履歴だけを保護します。</summary>
    /// <returns>別のキーの整理、元操作の確認、不要になった中間版の回収を順に検証します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task IntermediateHistoryIsReleasedOnlyAfterTheOriginalCommitIsConfirmedAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        const string scope = "state:cluster";
        PersistenceOptions options = new(backend);
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) =
            await DivergeAsync(files.Root, options, scope);
        DurableEntry current = Assert.Single(success.Entries);
        List<Guid> intermediate = [];
        foreach (int value in new[] { 21, 42, 84 })
        {
            Guid id = Guid.NewGuid();
            DurableReceipt next = await source.ApplyBatchAsync(id, [new(scope, current.Key, current.Version, NodeValue.FromObject(value))]);
            Assert.Equal(EOutcome.Succeeded, next.Outcome);
            current = Assert.Single(next.Entries);
            intermediate.Add(id);
        }
        Assert.False(await target.ImportAsync(await source.ExportAsync()));
        Guid unrelated = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(unrelated, [new(scope, "other", null, NodeValue.FromObject(1))])).Outcome);
        string[] versions = (await target.GetConflictsAsync(scope)).Select(entry => entry.Version).ToArray();
        Assert.Equal(2, versions.Length);
        Assert.Contains(current.Version, versions);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        await MaintainAsync(target, start, [0, 9, 32]);
        target = await OpenAsync(files.Root, "target", options);
        Assert.Equal("Persistence.HistoryExpired", (await target.ReadReceiptAsync(unrelated))!.Reason);
        foreach (Guid id in intermediate)
        {
            Assert.Equal(EOutcome.Succeeded, (await target.ReadReceiptAsync(id))!.Outcome);
        }
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.CommitAsync(success.OperationId)));
        DurableReceipt resolution = await target.ResolveConflictAsync(Guid.NewGuid(), scope, current.Key, versions, current.Value);
        Assert.Equal(EOutcome.Succeeded, resolution.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await target.CommitAsync(success.OperationId)).Outcome);
        DurableEntry resolved = Assert.Single(resolution.Entries);
        await VerifyAsync(target, pending, success, resolved);

        // 保護のために履歴の期限そのものを延ばすと、次の保守でも不要な版を回収できません。
        await MaintainAsync(target, start, [35, 38]);
        target = await OpenAsync(files.Root, "target", options);
        foreach (Guid id in intermediate)
        {
            Assert.Equal("Persistence.HistoryExpired", (await target.ReadReceiptAsync(id))!.Reason);
        }
        Assert.Equal(ContractJson.Hash(resolved), ContractJson.Hash(await target.ReadAsync(scope, current.Key)));
        Assert.Empty(await target.GetConflictsAsync(scope));
    }

    /// <summary>実際の時計は変えず、索引の更新・圧縮・削除を保守の基準日ごとに実行します。</summary>
    /// <returns>少量ずつ処理する保守を複数回通した状態です。</returns>
    private static async Task MaintainAsync(IDurableRepository store, DateTimeOffset start, int[] days)
    {
        using HistoryArchiveService archive = new(store);
        foreach (int day in days)
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), new(7, 30), start.AddDays(day)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>実際に競合している間も、解消に必要な版を双方向に交換できます。</summary>
    /// <returns>両候補の保持と、明示解消後の元結果の一致を確認します。</returns>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task BothPeersExchangeBranchesBeforeResolutionAsync(EStorageBackend backend, string scope)
    {
        using MediaTestFiles files = new();
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(backend), scope);
        Guid id = success.OperationId;
        RepositorySnapshot stale = await target.ExportAsync();
        RepositorySnapshot confirmed = await source.ExportAsync();
        Assert.False(await source.ImportAsync(stale));
        Assert.False(await target.ImportAsync(confirmed));
        Assert.Equal(2, (await source.GetConflictsAsync(scope)).Count);
        Assert.Equal(2, (await target.GetConflictsAsync(scope)).Count);
        Assert.Equal(await source.GetSharedVersionAsync(), await target.GetSharedVersionAsync());
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await source.ReadReceiptAsync(id)));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.CommitAsync(id)));
        Assert.Null(await target.ReadAsync(ReceiptReconciliation.AuditScope, id.ToString("N")));

        DurableEntry resolved = await ResolveAsync(target, scope);
        Assert.True(await target.ImportAsync(confirmed));
        await VerifyAsync(target, pending, success, resolved);
        Assert.True(await source.ImportAsync(await target.ExportAsync()));
        Assert.True(await source.ImportAsync(stale));
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await source.ReadReceiptAsync(id)));
        Assert.Null(await source.ReadAsync(ReceiptReconciliation.AuditScope, id.ToString("N")));
        Assert.Equal(await source.GetSharedVersionAsync(), await target.GetSharedVersionAsync());
    }

    /// <summary>同期を待たず、再起動前に解消した操作を元の媒体で確認できます。</summary>
    /// <returns>取消照会では補正せず、確定照会を繰り返しても現在値と監査記録を変えないことを確認します。</returns>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CommitAfterRestartProvesTheResolvedAncestorAsync(EStorageBackend backend, string scope)
    {
        using MediaTestFiles files = new();
        PersistenceOptions options = new(backend);
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, options, scope);
        DurableEntry resolved = await ResolveAsync(target, scope);
        target = await OpenAsync(files.Root, "target", options);
        Guid id = success.OperationId;
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.AbortPreparedAsync(id)));
        Assert.Equal(EOutcome.Succeeded, (await target.CommitAsync(id)).Outcome);
        await VerifyAsync(target, pending, success, resolved);
        Assert.True(await target.ImportAsync(await source.ExportAsync()));
        Assert.True(await source.ImportAsync(await target.ExportAsync()));
        Assert.Equal(await source.GetSharedVersionAsync(), await target.GetSharedVersionAsync());
    }

    /// <summary>履歴を後から受け取っても、全項目がそろい、競合を解消するまでは成功にしません。</summary>
    /// <returns>先行同期と背景取得、保留中の再起動、解消後の再取得を確認します。</returns>
    [Fact]
    public async Task DeferredSuccessWaitsForResolutionAsync()
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(), scope, true);
        RecoveryRepository outgoing = RecoveryRepository.Create(source)!;
        RecoveryRepository incoming = RecoveryRepository.Create(target)!;
        RepositorySnapshot snapshot = await outgoing.ReadAsync("source", DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Contains(snapshot.DeferredHistory!, entry => entry.OperationId == success.OperationId);
        Assert.False(await target.ImportAsync(snapshot));
        Assert.False(await source.ImportAsync(await incoming.ReadAsync("target", DateTimeOffset.UtcNow)));
        await incoming.FillAsync(await outgoing.ReadBodiesAsync(snapshot.DeferredHistory!));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.ReadReceiptAsync(success.OperationId)));
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await source.ReadReceiptAsync(success.OperationId)));
        Assert.Null(await target.ReadAsync(ReceiptReconciliation.AuditScope, success.OperationId.ToString("N")));
        target = await OpenAsync(files.Root, "target", new());
        incoming = RecoveryRepository.Create(target)!;
        IReadOnlyList<RecoveryRecord> remaining = (await incoming.PendingAsync()).Receipts;
        Assert.Equal(success.OperationId, Assert.Single(remaining).OperationId);
        DurableEntry resolved = await ResolveAsync(target, scope);
        Assert.Equal(1, await incoming.FillAsync(await outgoing.ReadBodiesAsync(remaining)));
        Assert.Equal(0, (await incoming.StatusAsync()).Pending);
        await VerifyAsync(target, pending, success, resolved);
        Assert.True(await source.ImportAsync(await target.ExportAsync()));
    }

    /// <summary>所有情報と指紋だけでは、未確認のキーや内容が異なる結果を補正できません。</summary>
    /// <returns>不正な同期は現在版の変更前に拒否し、正しい再同期には影響しないことを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task RejectsMismatchedReceiptsBeforeWritingAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        PersistenceOptions options = new(EStorageBackend.Sqlite, new Dictionary<EStoragePurpose, EStorageBackend> { [EStoragePurpose.Runtime] = backend });
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, options, scope, true);
        DurableEntry resolved = await ResolveAsync(target, scope);
        PersistenceOperationOwner owner = Assert.Single((await source.ExportAsync()).OperationOwners!, item => item.OperationId == success.OperationId);
        DurableEntry[] unrelated = [new(scope, "unrelated", Guid.NewGuid().ToString("N"), NodeValue.FromObject(4))];
        DurableEntry first = success.Entries[0], second = success.Entries[1];
        foreach (DurableReceipt different in new[]
        {
            success with { Entries = [first] },
            success with { Entries = [first, first] },
            success with { Entries = [first, second with { Key = "missing" }] },
            success with { Entries = [first, second with { Version = Guid.NewGuid().ToString("N") }] },
            success with { Entries = [first, second with { Value = null }] },
            success with { Entries = [first with { ParentVersion = null }, second] },
            success with { Fingerprint = "another" },
            success with { Outcome = EOutcome.Failed, Entries = [], Reason = "Persistence.Aborted" },
            pending with { Reason = "Persistence.PreparationMissing" },
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => target.ImportAsync(new(unrelated, [different], [owner with { Fingerprint = different.Fingerprint }])).AsTask());
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => target.ImportAsync(new(unrelated, [success])).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => target.ImportAsync(new(unrelated, [success], [owner with { Scopes = ["workflows"] }])).AsTask());
        Assert.Null(await target.ReadAsync(scope, "unrelated"));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.ReadReceiptAsync(success.OperationId)));
        Assert.True(await target.ImportAsync(await source.ExportAsync()));
        await VerifyAsync(target, pending, success, resolved);
    }

    /// <summary>一部の現在版しかない保存先に、結果の照会や履歴の受信で不足分を書き戻しません。</summary>
    /// <returns>全項目の裏付けを得てから補正されることを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task RequiresEveryKeyEvenWhenReceiptsMatchAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (IDurableRepository source, _, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(backend), scope, true);
        IDurableRepository partial = await OpenAsync(files.Root, "partial", new(backend));
        PersistenceOperationOwner owner = Assert.Single((await source.ExportAsync()).OperationOwners!, item => item.OperationId == success.OperationId);
        Assert.True(await partial.ImportAsync(new([success.Entries[0]], [pending], [owner])));
        Assert.True(await partial.ImportAsync(new([], [success], [owner])));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await partial.CommitAsync(success.OperationId)));
        Assert.Null(await partial.ReadAsync(scope, "other"));
        Assert.Null(await partial.ReadAsync(ReceiptReconciliation.AuditScope, success.OperationId.ToString("N")));
        Assert.True(await partial.ImportAsync(new([success.Entries[1]], [], [])));
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await partial.CommitAsync(success.OperationId)));
        await VerifyAsync(partial, pending, success, success.Entries[0]);
    }

    /// <summary>競合を解消した後に別の変更があっても、元の確定結果だけを照合します。</summary>
    /// <returns>中間の版をたどって確認し、現在値を巻き戻さないことを検証します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task CommitPreservesLaterChangesAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (_, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(backend), scope);
        DurableEntry resolved = await ResolveAsync(target, scope);
        DurableEntry later = Assert.Single((await target.ApplyBatchAsync(Guid.NewGuid(), [new(scope, resolved.Key, resolved.Version, NodeValue.FromObject(42))])).Entries);
        Assert.Equal(EOutcome.Succeeded, (await target.CommitAsync(success.OperationId)).Outcome);
        await VerifyAsync(target, pending, success, later);
    }

    /// <summary>未確認操作の子が競合候補になり、その履歴を整理してから孫の版で解消する順序を比較します。</summary>
    /// <returns>元操作を適用し直さず、後続版から成功を照合できることの確認です。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite, 0)]
    [InlineData(EStorageBackend.Sqlite, 9)]
    [InlineData(EStorageBackend.Sqlite, 32)]
    [InlineData(EStorageBackend.Json, 0)]
    [InlineData(EStorageBackend.Json, 9)]
    [InlineData(EStorageBackend.Json, 32)]
    public async Task SettlementCanProveAnAncestorAcrossIntermediateHistoryRetirementAsync(EStorageBackend backend, int days)
    {
        using MediaTestFiles files = new();
        const string scope = "state:cluster";
        PersistenceOptions options = new(backend);
        (IDurableRepository source, IDurableRepository target, DurableReceipt success, DurableReceipt pending) =
            await DivergeAsync(files.Root, options, scope, hold: true);
        DurableEntry original = Assert.Single(success.Entries);
        DurableEntry child = Assert.Single((await source.ApplyBatchAsync(Guid.NewGuid(), [new(scope, original.Key, original.Version, NodeValue.FromObject(77))])).Entries);
        Assert.False(await target.ImportAsync(await source.ExportAsync()));
        string[] versions = (await target.GetConflictsAsync(scope)).Select(item => item.Version).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, versions.Length);
        Assert.Contains(child.Version, versions);
        Assert.DoesNotContain(original.Version, versions);

        // 必要な中間版を残す実装でも、無関係な確定結果まで残し続けていないことを検証します。
        Guid finished = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(finished, [new(scope, "completed", null, NodeValue.FromObject(3))])).Outcome);
        using (HistoryArchiveService archive = new(target))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (int age in maintenanceDays.Where(value => value <= days))
            {
                for (int pass = 0; pass < 10; pass++)
                {
                    await archive.MaintainAsync(new(), new(7, 30), now.AddDays(age));
                }
                if (age == 9)
                {
                    Assert.True(0 < (await archive.ReadStatusAsync()).ArchivedRecords);
                }
            }
        }
        target = await OpenAsync(files.Root, "target", options);
        Assert.Equal(versions, (await target.GetConflictsAsync(scope)).Select(item => item.Version).Order(StringComparer.Ordinal));
        DurableReceipt? next = await target.ReadReceiptAsync(Guid.Parse(child.Version));
        Assert.NotNull(next);
        DurableReceipt finishedReceipt = Assert.IsType<DurableReceipt>(await target.ReadReceiptAsync(finished));
        if (days == 32)
        {
            Assert.Equal("Persistence.HistoryExpired", finishedReceipt.Reason);
        }
        else
        {
            Assert.Equal(EOutcome.Succeeded, finishedReceipt.Outcome);
            Assert.Equal(EOutcome.Succeeded, next.Outcome);
        }
        if (next.Outcome == EOutcome.Succeeded)
        {
            Assert.Equal(ContractJson.Hash(child), ContractJson.Hash(Assert.Single(next.Entries)));
        }
        else
        {
            Assert.Equal("Persistence.HistoryExpired", next.Reason);
        }
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.CommitAsync(success.OperationId)));
        DurableReceipt resolution = await target.ResolveConflictAsync(Guid.NewGuid(), scope, original.Key, versions, child.Value);
        Assert.Equal(EOutcome.Succeeded, resolution.Outcome);
        Assert.Equal(versions, Assert.Single(resolution.Entries).MergedVersions!.Order(StringComparer.Ordinal));
        Assert.Equal(EOutcome.Succeeded, (await ReplicationConfirmation.ReadStoredAsync(target, success.OperationId))?.Outcome);
        await VerifyAsync(target, pending, success, Assert.Single(resolution.Entries));
    }

    /// <summary>保存先の記録がない既存 DB では、背景取得も含めて元操作の所有先を推測しません。</summary>
    /// <returns>現在値だけが一致しても、元の結果と保留が残ることを確認します。</returns>
    [Fact]
    public async Task MissingLocalOwnerBlocksCorrectionAsync()
    {
        using MediaTestFiles files = new();
        (IDurableRepository source, _, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(), "workflow:test");
        string path = Directory.CreateDirectory(Path.Combine(files.Root, "unowned")).FullName;
        SqliteRepository legacy = new(Path.Combine(path, "state.db"));
        Assert.True(await legacy.ImportAsync(new(pending.Entries, [pending])));
        IDurableRepository target = await OpenAsync(files.Root, "unowned", new());
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.CommitAsync(success.OperationId)));
        RepositorySnapshot full = await source.ExportAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => target.ImportAsync(full).AsTask());
        RecoveryRepository incoming = RecoveryRepository.Create(target)!, outgoing = RecoveryRepository.Create(source)!;
        RepositorySnapshot snapshot = await outgoing.ReadAsync("source", DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.True(await target.ImportAsync(snapshot));
        await incoming.FillAsync(await outgoing.ReadBodiesAsync(snapshot.DeferredHistory!));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.ReadReceiptAsync(success.OperationId)));
        Assert.Equal(success.OperationId, Assert.Single((await incoming.PendingAsync()).Receipts).OperationId);
        Assert.Null(await target.ReadAsync(ReceiptReconciliation.AuditScope, success.OperationId.ToString("N")));
    }

    /// <summary>現在版が既に同期済みでも、複製元の結果照会だけで解消済みの競合を再確認できます。</summary>
    /// <returns>照会で準備を消費せず、解消後だけ元の確定結果を返すことを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task ParticipantQueryOnlyConfirmsProvenChangesAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (_, IDurableRepository target, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(backend), scope);
        ClusterOptions options = new(Guid.NewGuid().ToString("N"), "target", "host", "127.0.0.1", "127.255.255.255", LargeSynchronizationTests.Port(), 1, true, files.Root);
        PeerCluster peer = new(options, target);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        using ClusterReplication replication = new(peer, target);
        Guid other = Guid.NewGuid();
        DurableReceipt prepared = await target.PrepareAsync(other, [new(scope, "other", null, NodeValue.FromObject(7))]);
        Assert.Equal(EOutcome.Succeeded, prepared.Outcome);
        Assert.Equal(EOutcome.Unknown, (await QueryAsync(other)).Outcome);
        Assert.Equal(prepared.Fingerprint, await target.ReadPreparationAsync(other));
        Assert.Null(await target.ReadAsync(scope, "other"));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await QueryAsync(success.OperationId)));
        DurableEntry resolved = await ResolveAsync(target, scope);
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.ReadReceiptAsync(success.OperationId)));
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await QueryAsync(success.OperationId)));
        await VerifyAsync(target, pending, success, resolved);
        Assert.Equal(prepared.Fingerprint, await target.ReadPreparationAsync(other));

        async Task<DurableReceipt> QueryAsync(Guid id)
            => (await replication.ReceiveAsync("query", JsonSerializer.SerializeToElement(new ReplicationRequest(id, []))).ConfigureAwait(false)).Deserialize<DurableReceipt>()!;
    }

    /// <summary>他の版で同じ値が保存されていても、元の変更の証拠にはなりません。</summary>
    /// <returns>異なる操作の値や、一部のキーしかない元記録を成功にしないことを確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite, false)]
    [InlineData(EStorageBackend.Json, false)]
    [InlineData(EStorageBackend.Sqlite, true)]
    [InlineData(EStorageBackend.Json, true)]
    public async Task CannotProveAnotherVersionOrIncompleteRecordAsync(EStorageBackend backend, bool truncated)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (IDurableRepository source, _, DurableReceipt success, DurableReceipt pending) = await DivergeAsync(files.Root, new(backend), scope, true);
        IDurableRepository target = await OpenAsync(files.Root, "independent", new(backend));
        PersistenceOperationOwner owner = Assert.Single((await source.ExportAsync()).OperationOwners!, item => item.OperationId == success.OperationId);
        DurableEntry second = pending.Entries[1];
        if (truncated)
        {
            pending = pending with { Entries = [pending.Entries[0]] };
        }
        else
        {
            second = second with { Version = Guid.NewGuid().ToString("N") };
        }
        Assert.True(await target.ImportAsync(new([success.Entries[0], second], [pending], [owner])));
        Assert.Equal(ContractJson.Hash(pending), ContractJson.Hash(await target.CommitAsync(success.OperationId)));
        Assert.Null(await target.ReadAsync(ReceiptReconciliation.AuditScope, success.OperationId.ToString("N")));
    }

    /// <summary>競合の解消を準備した後にさらに分岐しても、全候補を含む元の要求を照合できます。</summary>
    /// <returns>通常の変更と異なる解消要求の指紋と、その後の解消版を確認します。</returns>
    [Theory]
    [InlineData(EStorageBackend.Sqlite)]
    [InlineData(EStorageBackend.Json)]
    public async Task ConflictingResolutionRetainsItsOriginalParentsAsync(EStorageBackend backend)
    {
        using MediaTestFiles files = new();
        string scope = "workflow:test";
        (IDurableRepository source, IDurableRepository target, _, _) = await DivergeAsync(files.Root, new(backend), scope);
        Assert.False(await source.ImportAsync(await target.ExportAsync()));
        string[] versions = (await source.GetConflictsAsync(scope)).Select(entry => entry.Version).Order(StringComparer.Ordinal).ToArray();
        Guid id = Guid.NewGuid();
        IReadOnlyList<DurableMutation> request = await source.StampAsync([new(scope, "item", null, NodeValue.FromObject(3), versions)]);
        Assert.Equal(EOutcome.Succeeded, (await source.PrepareAsync(id, request)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await target.PrepareAsync(id, request)).Outcome);
        IDurableRepository extra = await OpenAsync(files.Root, "extra", new(backend));
        Assert.Equal(EOutcome.Succeeded, (await extra.ApplyBatchAsync(Guid.NewGuid(), [new(scope, "item", null, NodeValue.FromObject(4))])).Outcome);
        Assert.False(await target.ImportAsync(await extra.ExportAsync()));
        DurableReceipt success = await source.CommitAsync(id);
        DurableReceipt pending = await target.CommitAsync(id);
        Assert.Equal(EOutcome.Succeeded, success.Outcome);
        Assert.Equal(PreparedCommit.ConflictReason, pending.Reason);
        DurableEntry resolved = await ResolveAsync(target, scope);
        Assert.Equal(EOutcome.Succeeded, (await target.CommitAsync(id)).Outcome);
        await VerifyAsync(target, pending, success, resolved);
    }

    /// <summary>実際の保存先を分離し、準備と確定の間に別の現在版を受信します。</summary>
    /// <returns>同じ変更を確定した複製元と、競合を保持した参加者です。</returns>
    private static async Task<(IDurableRepository Source, IDurableRepository Target, DurableReceipt Success, DurableReceipt Pending)> DivergeAsync(string root, PersistenceOptions options, string scope, bool multiple = false, bool hold = false)
    {
        IDurableRepository competing = await OpenAsync(root, "competing", options).ConfigureAwait(false);
        IDurableRepository source = await OpenAsync(root, "source", options).ConfigureAwait(false);
        IDurableRepository target = await OpenAsync(root, "target", options).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, (await competing.ApplyBatchAsync(Guid.NewGuid(), [new(scope, "item", null, NodeValue.FromObject(-1))]).ConfigureAwait(false)).Outcome);
        DurableEntry parent = Assert.Single((await source.ApplyBatchAsync(Guid.NewGuid(), [new(scope, "item", null, NodeValue.FromObject(0))]).ConfigureAwait(false)).Entries);
        Assert.True(await target.ImportAsync(await source.ExportAsync().ConfigureAwait(false)).ConfigureAwait(false));
        List<DurableMutation> mutations = [new(scope, "item", parent.Version, NodeValue.FromObject(1)) { AwaitAcknowledgement = hold }];
        if (multiple)
        {
            mutations.Add(new(scope, "other", null, NodeValue.FromObject(2)));
        }
        Guid id = Guid.NewGuid();
        IReadOnlyList<DurableMutation> stamped = await source.StampAsync(mutations).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, (await source.PrepareAsync(id, stamped).ConfigureAwait(false)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await target.PrepareAsync(id, stamped).ConfigureAwait(false)).Outcome);
        Assert.False(await target.ImportAsync(await competing.ExportAsync().ConfigureAwait(false)).ConfigureAwait(false));
        DurableReceipt success = await source.CommitAsync(id).ConfigureAwait(false);
        DurableReceipt pending = await target.CommitAsync(id).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, success.Outcome);
        Assert.Equal(EOutcome.Unknown, pending.Outcome);
        Assert.Equal(PreparedCommit.ConflictReason, pending.Reason);
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(pending with { Outcome = EOutcome.Succeeded, Reason = null }));
        Assert.Null(await target.ReadPreparationAsync(id).ConfigureAwait(false));
        return (source, target, success, pending);
    }

    /// <summary>明示解消で元操作とは異なる版を作ります。</summary>
    /// <returns>両方の候補を親に持つ現在版です。</returns>
    private static async Task<DurableEntry> ResolveAsync(IDurableRepository target, string scope)
    {
        string[] versions = (await target.GetConflictsAsync(scope).ConfigureAwait(false)).Select(entry => entry.Version).Distinct().ToArray();
        Assert.Equal(2, versions.Length);
        DurableReceipt resolution = await target.ApplyBatchAsync(Guid.NewGuid(), [new(scope, "item", null, NodeValue.FromObject(1), versions)]).ConfigureAwait(false);
        Assert.Equal(EOutcome.Succeeded, resolution.Outcome);
        return Assert.Single(resolution.Entries);
    }

    /// <summary>元結果を補正しても現在版を元の版に戻さないことを確認します。</summary>
    /// <returns>補正前後の監査記録と同じ操作の再照会結果を検証します。</returns>
    private static async Task VerifyAsync(IDurableRepository target, DurableReceipt pending, DurableReceipt success, DurableEntry resolved)
    {
        Guid id = pending.OperationId;
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await target.ReadReceiptAsync(id).ConfigureAwait(false)));
        DurableEntry? audit = await target.ReadAsync(ReceiptReconciliation.AuditScope, id.ToString("N")).ConfigureAwait(false);
        Assert.NotNull(audit);
        Assert.Equal(ContractJson.Hash(pending), audit.Value!.Json.GetProperty("OriginalHash").GetString());
        Assert.Equal(ContractJson.Hash(success), audit.Value.Json.GetProperty("ConfirmedHash").GetString());
        Assert.Equal(audit.Key, Assert.Single(await target.ListAsync(audit.Scope).ConfigureAwait(false)).Key);
        Assert.Equal(audit.Key, (await target.ReadWithConflictsAsync(audit.Scope, audit.Key).ConfigureAwait(false)).Entry?.Key);
        Assert.Equal(audit.Key, Assert.Single(await target.ObserveAsync(audit.Scope, new Dictionary<string, string>()).ConfigureAwait(false)).Key);
        Assert.Equal(ContractJson.Hash(success), ContractJson.Hash(await target.CommitAsync(id).ConfigureAwait(false)));
        Assert.Equal(ContractJson.Hash(audit), ContractJson.Hash(await target.ReadAsync(audit.Scope, audit.Key).ConfigureAwait(false)));
        Assert.Equal(ContractJson.Hash(resolved), ContractJson.Hash(await target.ReadAsync(resolved.Scope, resolved.Key).ConfigureAwait(false)));
        Assert.Empty(await target.GetConflictsAsync(resolved.Scope).ConfigureAwait(false));
    }

    /// <summary>本番と同じ用途別の保存経路を使います。</summary>
    /// <returns>指定した試験用ディレクトリの保存先です。</returns>
    private static Task<IDurableRepository> OpenAsync(string root, string peer, PersistenceOptions options)
        => RepositoryFactory.CreateAsync(Path.Combine(root, peer), peer, options);
}
