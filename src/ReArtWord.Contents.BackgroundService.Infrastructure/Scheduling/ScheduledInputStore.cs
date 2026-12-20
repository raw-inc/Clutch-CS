using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Runtime.Scheduling;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;

/// <summary>予定位置と入力を同じ取引で保存し、未完了分の保持量を制限します。</summary>
public sealed class ScheduledInputStore : IDisposable
{
    internal static string InputScope => "execution:scheduled-inputs";
    internal static string IndexScope => "execution:scheduled-index";
    internal static string IndexKey => "active";
    private readonly PeerCluster cluster;
    private readonly IDurableRepository repository;
    private readonly ScheduleConfirmation confirmation;
    private static long RetentionBytes => 128L * 1024 * 1024;
    private readonly SemaphoreSlim changes = new(1, 1);

    /// <summary>ローカルで保持を確定した入力を、実行管理へ登録します。</summary>
    internal event Action<ScheduledInputRecord, bool>? Reserved;

    /// <summary>既存の保存と共有確認を予定入力にも使用します。</summary>
    public ScheduledInputStore(PeerCluster cluster, IDurableRepository repository)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(repository);
        this.cluster = cluster;
        this.repository = repository;
        confirmation = new(cluster, repository);
    }

    /// <summary>入力、索引、進行位置をまとめて保存します。確定した版競合だけは新しい索引で再検査します。</summary>
    /// <returns>その回の保持を含む原子的な保存結果。</returns>
    internal async ValueTask<DurableReceipt> ReserveAsync(ScheduleInputSnapshot input, bool local,
        Func<Guid, IReadOnlyList<PeerInfo>, string?, DurableMutation> progress, CancellationToken cancellationToken = default){
        long bytes = JsonSerializer.SerializeToUtf8Bytes(input, ContractJson.Options).LongLength;
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                (ScheduledInputIndex Index, DurableEntry? Entry) current;
                try
                {
                    current = await IndexAsync(local, cancellationToken).ConfigureAwait(false);
                }
                catch (ScheduleStateException error)
                {
                    EOutcome outcome = error.BeforeReservation ? EOutcome.NotExecuted
                                                               : EOutcome.Unknown;
                    return new(Guid.Empty, string.Empty, outcome, [], error.Reason);
                }
                catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or System.Data.Common.DbException or JsonException)
                {
                    return new(Guid.Empty, string.Empty, EOutcome.Unknown, [], "schedule.indexUnconfirmed");
                }
                Guid id = Guid.NewGuid();
                PeerInfo[] members = Members(local);
                NodeValue? timing = null;
                long retained = bytes;
                if (input.Schedule.MissedPolicy == EScheduleMissedPolicy.Within && input.Targets.Values.Any(target => target.Peers.Any(peer => !PeerStatusRules.CanParticipate(peer.Status))))
                {
                    ScheduleClockBound[] bounds = await ScheduleClockBound.CaptureAsync(cluster, local, members, input.Schedule, cancellationToken).ConfigureAwait(false);
                    timing = NodeValue.FromObject(bounds);
                    retained += JsonSize.Measure(timing);
                }
                if (512 <= current.Index.Entries.Count || RetentionBytes < current.Index.Entries.Sum(entry => entry.Bytes) + retained)
                {
                    return await RejectAsync(progress, local, "schedule.retentionCapacity", cancellationToken).ConfigureAwait(false);
                }
                ScheduledInputRecord record = new(input.Id, input.Definition.Id, input.Revision, input.Source, cluster.LocalPeerId, cluster.LocalInstanceId,
                    false, id, members, input);
                ScheduledInputIndex next = new(id, members, [.. current.Index.Entries, new(input.Id, input.Definition.Id, retained, cluster.LocalPeerId, cluster.LocalInstanceId, false)]);
                List<DurableMutation> mutations = [progress(id, members, null), new(Scope(InputScope, local), input.Id.ToString("N"), null, NodeValue.FromObject(record)),
                    new(Scope(IndexScope, local), IndexKey, current.Entry?.Version, NodeValue.FromObject(next))];
                if (timing is not null)
                {
                    mutations.Add(new(Scope(ScheduleClockBound.Scope, local), input.Id.ToString("N"), null, timing));
                }
                DurableReceipt saved = await SaveAsync(id, mutations, members, local, cancellationToken).ConfigureAwait(false);
                if (saved.Outcome == EOutcome.Succeeded)
                {
                    Reserved?.Invoke(record, local);
                    return saved;
                }
                string conflict = "Persistence.VersionConflict";
                if (saved.Outcome != EOutcome.Failed || !string.Equals(saved.Reason, conflict, StringComparison.Ordinal))
                {
                    return saved;
                }
            }
            return await RejectAsync(progress, local, "schedule.indexBusy", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            changes.Release();
        }
    }

    /// <summary>保持できない回も予定位置へ記録し、担当交代で同じ回を再発生させません。</summary>
    /// <returns>拒否の記録を確定できた場合は未実行、それ以外は保存の確認結果。</returns>
    private async ValueTask<DurableReceipt> RejectAsync(Func<Guid, IReadOnlyList<PeerInfo>, string?, DurableMutation> progress, bool local, string reason,
        CancellationToken cancellationToken = default){
        Guid id = Guid.NewGuid();
        PeerInfo[] members = Members(local);
        DurableReceipt saved = await SaveAsync(id, [progress(id, members, reason)], members, local, cancellationToken).ConfigureAwait(false);
        if (saved.Outcome == EOutcome.Succeeded)
        {
            return saved with { Outcome = EOutcome.NotExecuted, Reason = reason };
        }
        return saved;
    }

    /// <summary>未完了の索引を、元の確定内容と照合して読みます。</summary>
    /// <returns>確認済み索引と比較更新用の版。</returns>
    internal async ValueTask<(ScheduledInputIndex Index, DurableEntry? Entry)> IndexAsync(bool local, CancellationToken cancellationToken = default)
    {
        string scope = Scope(IndexScope, local);
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(scope, IndexKey, cancellationToken).ConfigureAwait(false);
        if (conflicts.Count != 0)
        {
            throw new ScheduleStateException("schedule.indexConflict");
        }
        if (entry is null)
        {
            return (new(Guid.Empty, [], []), null);
        }
        ScheduledInputIndex? index = ScheduleConfirmation.ReadValue<ScheduledInputIndex>(entry);
        if (index is null || 512 < index.Entries.Count || index.Entries.Any(item => item is null || item.Id == Guid.Empty || item.Bytes < 0 || RetentionBytes < item.Bytes)
            || RetentionBytes < index.Entries.Sum(item => item.Bytes) || index.Entries.Select(item => item.Id).Distinct().Count() != index.Entries.Count)
        {
            throw new ScheduleStateException("schedule.indexUnconfirmed");
        }
        ReplicatedEntryConfirmation.EConfirmation state = await confirmation.InspectAsync(entry, index.ChangeId, index.ConfirmedPeers, local, cancellationToken).ConfigureAwait(false);
        if (state == ReplicatedEntryConfirmation.EConfirmation.HistoryPending)
        {
            throw new ScheduleStateException("schedule.historyPending");
        }
        if (state == ReplicatedEntryConfirmation.EConfirmation.Expired)
        {
            entry = await confirmation.RenewAsync(entry, index.ChangeId, index.ConfirmedPeers, local,
                (id, members) => NodeValue.FromObject(index with { ChangeId = id, ConfirmedPeers = members }), cancellationToken).ConfigureAwait(false);
            index = entry?.Value?.Json.Deserialize<ScheduledInputIndex>(ContractJson.Options);
        }
        if (index is null || state == ReplicatedEntryConfirmation.EConfirmation.Unconfirmed)
        {
            throw new ScheduleStateException("schedule.indexUnconfirmed");
        }
        return (index, entry);
    }

    /// <summary>一件の内容と、その内容を確定した証拠を読みます。</summary>
    /// <returns>保持した入力の現在の記録。</returns>
    internal async ValueTask<(ScheduledInputRecord Record, DurableEntry Entry)?> ReadAsync(Guid id, bool local, CancellationToken cancellationToken = default)
    {
        string scope = Scope(InputScope, local);
        string key = id.ToString("N");
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(scope, key, cancellationToken).ConfigureAwait(false);
        if (conflicts.Any(candidate => string.Equals(candidate.Key, key, StringComparison.Ordinal)))
        {
            throw new ScheduleStateException("schedule.inputConflict");
        }
        if (entry is null)
        {
            return null;
        }
        ScheduledInputRecord? record = ScheduleConfirmation.ReadValue<ScheduledInputRecord>(entry);
        if (record is null || record.Id != id || record.Outcome is null && !record.HasOriginalInput())
        {
            throw new ScheduleStateException("schedule.inputUnconfirmed");
        }
        ReplicatedEntryConfirmation.EConfirmation state = await confirmation.InspectAsync(entry, record.ChangeId, record.ConfirmedPeers, local, cancellationToken).ConfigureAwait(false);
        if (state == ReplicatedEntryConfirmation.EConfirmation.HistoryPending)
        {
            throw new ScheduleStateException("schedule.historyPending");
        }
        if (state == ReplicatedEntryConfirmation.EConfirmation.Confirmed)
        {
            return (record, entry);
        }
        if (state == ReplicatedEntryConfirmation.EConfirmation.Expired && record.Outcome is not null)
        {
            throw new ScheduleStateException("schedule.inputHistoryExpired");
        }
        if (state == ReplicatedEntryConfirmation.EConfirmation.Expired)
        {
            ScheduledInputIndex index = (await IndexAsync(local, cancellationToken).ConfigureAwait(false)).Index;
            if (index.Entries.SingleOrDefault(item => item.Id == id)?.Matches(record) == true)
            {
                entry = await confirmation.RenewAsync(entry, record.ChangeId, record.ConfirmedPeers, local,
                    (change, members) => NodeValue.FromObject(record with { ChangeId = change, ConfirmedPeers = members }), cancellationToken).ConfigureAwait(false);
                record = entry?.Value?.Json.Deserialize<ScheduledInputRecord>(ContractJson.Options);
                if (record is not null && entry is not null)
                {
                    return (record, entry);
                }
            }
        }
        throw new ScheduleStateException("schedule.inputUnconfirmed");
    }

    /// <summary>索引と本文が一致する回だけを引き継ぎます。読み取り中の完了や担当交代は次回の巡回に任せます。</summary>
    /// <returns>現在も同じ状態の未完了入力、または索引が更新されていれば null です。</returns>
    internal async ValueTask<ScheduledInputRecord?> ReadIndexedAsync(ScheduledInputIndexEntry position, bool local, CancellationToken cancellationToken = default)
    {
        ScheduledInputRecord? record = (await ReadAsync(position.Id, local, cancellationToken).ConfigureAwait(false))?.Record;
        if (record is not null && position.Matches(record))
        {
            return record;
        }
        if ((await IndexAsync(local, cancellationToken).ConfigureAwait(false)).Index.Entries.Contains(position))
        {
            throw new ScheduleStateException();
        }
        return null;
    }

    /// <summary>管理実体・配送許可・完了結果を索引と同時に比較更新します。</summary>
    /// <returns>確定した記録。条件が変わった場合や共有不明の場合はnull。</returns>
    internal async ValueTask<ScheduledInputRecord?> ChangeAsync(Guid inputId, bool local, Func<ScheduledInputRecord, ScheduledInputRecord?> change,
        CancellationToken cancellationToken = default){
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                (ScheduledInputIndex Index, DurableEntry? Entry) index = await IndexAsync(local, cancellationToken).ConfigureAwait(false);
                (ScheduledInputRecord Record, DurableEntry Entry)? current = await ReadAsync(inputId, local, cancellationToken).ConfigureAwait(false);
                if (current is null)
                {
                    return null;
                }
                ScheduledInputRecord? next = change(current.Value.Record);
                if (next is null || next.Id != inputId || current.Value.Record.CancellationRequested && !next.CancellationRequested || current.Value.Record.DispatchPermitted && (!next.DispatchPermitted
                    || !string.Equals(next.OwnerPeerId, current.Value.Record.OwnerPeerId, StringComparison.Ordinal) || next.OwnerInstanceId != current.Value.Record.OwnerInstanceId))
                {
                    return null;
                }
                ScheduledInputIndexEntry? position = index.Index.Entries.FirstOrDefault(entry => entry.Id == inputId);
                if (current.Value.Record.Outcome is null && position?.Matches(current.Value.Record) != true || position is null && next.Outcome is null)
                {
                    return null;
                }
                if (next == current.Value.Record)
                {
                    return next;
                }
                if (await repository.HasPendingWriteAsync(current.Value.Entry.Scope, current.Value.Entry.Key, cancellationToken).ConfigureAwait(false)
                    || await repository.HasPendingWriteAsync(Scope(IndexScope, local), IndexKey, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }
                Guid operation = Guid.NewGuid();
                PeerInfo[] members = Members(local);
                next = next with { ChangeId = operation, ConfirmedPeers = members };
                List<ScheduledInputIndexEntry> entries = index.Index.Entries.Where(entry => entry.Id != inputId).ToList();
                if (next.Outcome is null)
                {
                    entries.Add(position! with { OwnerPeerId = next.OwnerPeerId, OwnerInstanceId = next.OwnerInstanceId, DispatchPermitted = next.DispatchPermitted });
                }
                else
                {
                    next = next with { Input = null };
                }
                ScheduledInputIndex nextIndex = new(operation, members, entries);
                List<DurableMutation> mutations = [new(Scope(InputScope, local), inputId.ToString("N"), current.Value.Entry.Version, NodeValue.FromObject(next)),
                    new(Scope(IndexScope, local), IndexKey, index.Entry?.Version, NodeValue.FromObject(nextIndex))];
                if (next.Outcome is not null && current.Value.Record.Input?.Schedule.MissedPolicy == EScheduleMissedPolicy.Within)
                {
                    string scope = Scope(ScheduleClockBound.Scope, local);
                    DurableEntry? evidence = await repository.ReadAsync(scope, inputId.ToString("N"), cancellationToken).ConfigureAwait(false);
                    if (evidence?.Value is not null)
                    {
                        mutations.Add(new(scope, evidence.Key, evidence.Version, null));
                    }
                }
                DurableReceipt saved = await SaveAsync(operation, mutations, members, local, cancellationToken).ConfigureAwait(false);
                if (saved.Outcome == EOutcome.Succeeded)
                {
                    return next;
                }
                string conflict = "Persistence.VersionConflict";
                if (saved.Outcome != EOutcome.Failed || !string.Equals(saved.Reason, conflict, StringComparison.Ordinal))
                {
                    return null;
                }
            }
            return null;
        }
        finally
        {
            changes.Release();
        }
    }

    /// <summary>現在の起動実体向けに確定した許容期限だけを引き継ぎます。</summary>
    /// <returns>旧形式・別実体・競合した証拠は確認不能です。</returns>
    internal async Task<ScheduleAllowance> ReadAllowanceAsync(Guid id, bool local, CancellationToken cancellationToken = default)
    {
        (DurableEntry? entry, IReadOnlyList<DurableEntry> conflicts) = await repository.ReadWithConflictsAsync(Scope(ScheduleClockBound.Scope, local), id.ToString("N"), cancellationToken).ConfigureAwait(false);
        if (conflicts.Count != 0 || entry?.Value is null)
        {
            return default;
        }
        ScheduleClockBound? bound = entry.Value.Json.Deserialize<ScheduleClockBound[]>(ContractJson.Options)?.SingleOrDefault(item => item.Instance == cluster.LocalInstanceId);
        return bound?.Restore(cluster.AdmissionClock.Capture, TimeProvider.System) ?? default;
    }

    /// <summary>ローカル実行の記録を共有索引へ混ぜません。</summary>
    /// <returns>記録を保持する実保存領域。</returns>
    internal string Scope(string name, bool local)
    {
        if (local)
        {
            return "peer:" + cluster.LocalPeerId + ":" + name;
        }
        return name;
    }

    /// <summary>今回の保存で確認する実体集合を取得します。</summary>
    /// <returns>現在の共有参加者、ローカル保存なら自Peerだけ。</returns>
    private PeerInfo[] Members(bool local) => cluster.GetPeers().Where(peer => PeerStatusRules.CanParticipate(peer.Status) || local && peer.InstanceId == cluster.LocalInstanceId).ToArray();

    /// <summary>同じ取引をローカルまたは固定参加者へ保存します。</summary>
    /// <returns>原子的な保存の確認結果。</returns>
    private ValueTask<DurableReceipt> SaveAsync(Guid id, IReadOnlyList<DurableMutation> mutations, IReadOnlyList<PeerInfo> members, bool local, CancellationToken cancellationToken = default)
    {
        if (local)
        {
            return repository.ApplyBatchAsync(id, mutations, cancellationToken);
        }
        return cluster.ReplicateFixedAsync(id, mutations, members, cancellationToken);
    }

    /// <summary>進行中の操作が終了した後に、ローカルの更新受付を解放します。</summary>
    public void Dispose() => changes.Dispose();
}
