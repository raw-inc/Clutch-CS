using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;

/// <summary>固定範囲の保護・適用・補償と解除を実行します。</summary>
internal sealed class SnapshotRestoration(PeerCluster cluster, SnapshotCatalog catalog, SnapshotRequestSender sender, SnapshotEndpoint endpoint, SnapshotEditProtection protection, SnapshotEditorArbitration editors)
{
    private readonly List<SnapshotTarget> locked = [];
    private readonly SnapshotRestoreJournal journal = catalog.OpenRestoreJournal();
    private SnapshotRestoreProgress progress = new(null, [], null, []);

    /// <summary>固定参加集合の下で準備・適用・比較・補償を行います。</summary>
    /// <returns>全体結果。</returns>
    public async Task<SnapshotRestoreResult> RestoreAsync(Guid operationId, PeerInfo[] members, Dictionary<SnapshotTarget, SnapshotRecord?> selected, Dictionary<SnapshotTarget, SnapshotTargetResult> results, CancellationToken cancellationToken = default)
    {
        try
        {
            progress = await journal.LoadAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (progress.BeforeRelease is null)
            {
                SnapshotRestoreResult result = await RestoreCoreAsync(operationId, members, selected, results, cancellationToken).ConfigureAwait(false);
                if (result.Outcome == EOutcome.Unknown)
                {
                    return result;
                }

                // 一台でも解放すると、その実体が保持していた準備結果は失われます。再開時は解除だけを続けます。
                progress = progress with { BeforeRelease = result, Locked = locked.ToArray() };
                await journal.SaveAsync(progress, CancellationToken.None).ConfigureAwait(false);
            }
            if (!progress.BeforeRelease.Targets.Select(target => target.Target).SequenceEqual(results.Keys)
                || progress.Locked.Any(target => !selected.ContainsKey(target)))
            {
                return new(operationId, EOutcome.Unknown, [], "Snapshot.OperationMismatch");
            }
            return await ReleaseAsync(operationId, members, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new SnapshotRestoreResult(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.OperationInterrupted");
        }
    }

    /// <summary>処理結果と保護解除の確認を別々に保持します。</summary>
    /// <returns>適用または補償の結果です。</returns>
    private async Task<SnapshotRestoreResult> RestoreCoreAsync(Guid operationId, PeerInfo[] members, Dictionary<SnapshotTarget, SnapshotRecord?> selected, Dictionary<SnapshotTarget, SnapshotTargetResult> results, CancellationToken cancellationToken = default)
    {
        Dictionary<SnapshotTarget, NodeValue> before = [];
        bool unknown = false;
        try
        {
            SnapshotEditLock[] desired = selected.Keys.Select(target => endpoint.EditLock(operationId, target)).OfType<SnapshotEditLock>().DistinctBy(ContractJson.Hash).ToArray();
            ConfigurationPhaseResult reserved = await ConfirmProtectionAsync(operationId, desired, cancellationToken).ConfigureAwait(false);
            if (reserved.Outcome != EOutcome.Succeeded)
            {
                return new SnapshotRestoreResult(operationId, reserved.Outcome, results.Values.ToArray(), reserved.Reason);
            }
            if (progress.Backups.Count == 0)
            {
                SnapshotRestorePreparation editing = await editors.PrepareAsync(new SnapshotRestoreRequest(operationId, selected.Keys.Select(target => new SnapshotSelection(target)).ToArray()), cancellationToken).ConfigureAwait(false);
                if (!editing.Ready)
                {
                    return new SnapshotRestoreResult(operationId, EOutcome.NotExecuted, results.Values.ToArray(), editing.Reason);
                }
            }
            foreach (KeyValuePair<SnapshotTarget, SnapshotRecord?> item in selected)
            {
                PeerInfo? peer = members.FirstOrDefault(member => string.Equals(member.PeerId, item.Key.PeerId, StringComparison.Ordinal));
                if (peer is null || !MembersRemain(members))
                {
                    if (progress.Backups.Count != 0)
                    {
                        return new(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.OriginalParticipantUnavailable");
                    }
                    return new SnapshotRestoreResult(operationId, EOutcome.NotExecuted, results.Values.ToArray(), "Snapshot.ParticipantUnavailable");
                }
                Guid backupId = StepId(operationId, item.Key, "backup");
                locked.Add(item.Key);
                Dictionary<string, NodeValue> configurations = selected.Where(pair => pair.Value is not null && pair.Key.Kind == ESnapshotKind.Configuration && string.Equals(pair.Key.PeerId, peer.PeerId, StringComparison.Ordinal)).ToDictionary(pair => pair.Key.Id, pair => pair.Value!.Value);
                Dictionary<string, NodeValue> runtimeStates = selected.Where(pair => pair.Value is not null && pair.Key.Kind == ESnapshotKind.Runtime && string.Equals(pair.Key.PeerId, peer.PeerId, StringComparison.Ordinal)).ToDictionary(pair => pair.Key.Id, pair => pair.Value!.Value);
                Dictionary<string, SnapshotTarget> configurationTargets = selected.Keys.Where(target => target.Kind == ESnapshotKind.Configuration && string.Equals(target.PeerId, peer.PeerId, StringComparison.Ordinal)).ToDictionary(target => target.Id);
                ClusterResponse prepared = await sender.SendStepAsync("prepare", "prepare", peer, new SnapshotStep(operationId, item.Key, item.Value?.Value, configurations, runtimeStates, configurationTargets), cancellationToken).ConfigureAwait(false);
                if (prepared.Outcome != EOutcome.Succeeded || prepared.Value is null)
                {
                    if (prepared.Outcome == EOutcome.Succeeded || progress.Backups.ContainsKey(backupId))
                    {
                        return new(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.PreparationUnconfirmed");
                    }
                    return new SnapshotRestoreResult(operationId, prepared.Outcome, results.Values.ToArray(), prepared.Reason);
                }
                before.Add(item.Key, prepared.Value);
                ConfigurationPhaseResult backup = await ConfirmBackupAsync(backupId, item.Key, prepared.Value, members, cancellationToken).ConfigureAwait(false);
                if (backup.Outcome != EOutcome.Succeeded)
                {
                    return new SnapshotRestoreResult(operationId, backup.Outcome, results.Values.ToArray(), "Snapshot.BackupUnconfirmed");
                }
            }
            bool failed = false;
            foreach (KeyValuePair<SnapshotTarget, SnapshotRecord?> item in selected.Where(item => item.Value is not null).OrderBy(item => item.Key.Kind == ESnapshotKind.Runtime))
            {
                PeerInfo peer = members.Single(member => string.Equals(member.PeerId, item.Key.PeerId, StringComparison.Ordinal));
                if (!MembersRemain(members))
                {
                    failed = true;
                    break;
                }
                ClusterResponse applied = await SendAsync("apply", operationId, item.Key, peer, item.Value!.Value, cancellationToken).ConfigureAwait(false);
                if (applied.Outcome == EOutcome.Succeeded)
                {
                    applied = await SendAsync("compare", operationId, item.Key, peer, item.Value.Value, cancellationToken).ConfigureAwait(false);
                }
                results[item.Key] = results[item.Key] with { Apply = new ConfigurationPhaseResult(applied.Outcome, applied.Reason) };
                if (applied.Outcome != EOutcome.Succeeded)
                {
                    unknown = applied.Outcome == EOutcome.Unknown;
                    failed = true;
                    break;
                }
            }
            if (unknown)
            {
                return new SnapshotRestoreResult(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.ApplyUnconfirmed");
            }
            if (failed || !MembersRemain(members))
            {
                await CompensateAsync(operationId, members, before, results, cancellationToken).ConfigureAwait(false);
                if (results.Values.Any(item => item.Compensation.Outcome == EOutcome.Unknown))
                {
                    return new SnapshotRestoreResult(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.CompensationUnconfirmed");
                }
                return new SnapshotRestoreResult(operationId, EOutcome.Failed, results.Values.ToArray(), "Snapshot.RestoreFailed");
            }
            return new SnapshotRestoreResult(operationId, EOutcome.Succeeded, results.Values.ToArray());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new SnapshotRestoreResult(operationId, EOutcome.Unknown, results.Values.ToArray(), "Snapshot.OperationInterrupted");
        }
    }

    /// <summary>取得済みの保護を再取得せず、同じ所有者と範囲が残っていることを確かめます。</summary>
    /// <returns>当初の編集保護の確認結果です。</returns>
    private async Task<ConfigurationPhaseResult> ConfirmProtectionAsync(Guid id, SnapshotEditLock[] desired, CancellationToken cancellationToken = default)
    {
        if (desired.Length == 0)
        {
            return new(EOutcome.Succeeded);
        }
        string expected = ContractJson.Hash(desired.Select(ContractJson.Hash).Order(StringComparer.Ordinal).ToArray());
        if (progress.Protection is not null)
        {
            IReadOnlyList<SnapshotEditLock> current = await protection.ReadAsync(cancellationToken).ConfigureAwait(false);
            string actual = ContractJson.Hash(current.Where(item => item.OperationId == id).Select(ContractJson.Hash).Order(StringComparer.Ordinal).ToArray());
            if (!string.Equals(progress.Protection, expected, StringComparison.Ordinal) || !string.Equals(actual, expected, StringComparison.Ordinal))
            {
                return new(EOutcome.Unknown, "Snapshot.ProtectionUnconfirmed");
            }
            return new(EOutcome.Succeeded);
        }
        ConfigurationPhaseResult result = await protection.AcquireAsync(id, desired, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == EOutcome.Succeeded)
        {
            progress = progress with { Protection = expected };
            await journal.SaveAsync(progress, CancellationToken.None).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>退避の複製結果は履歴保守で失われます。確定した退避と同じ対象・内容の場合だけ、確認済みの段階を引き継ぎます。</summary>
    /// <returns>元の適用前の状態を退避できているかどうかです。</returns>
    private async Task<ConfigurationPhaseResult> ConfirmBackupAsync(Guid id, SnapshotTarget target, NodeValue value, PeerInfo[] members, CancellationToken cancellationToken = default)
    {
        string hash = ContractJson.Hash(value);
        SnapshotRecord? saved = await catalog.ReadAsync(id.ToString("N"), cancellationToken).ConfigureAwait(false);
        if (saved is not null && (!string.Equals(saved.Hash, hash, StringComparison.Ordinal) || !SnapshotNodeSelection.Covers(saved, target)))
        {
            return new(EOutcome.Unknown, "Snapshot.BackupMismatch");
        }
        if (progress.Backups.TryGetValue(id, out string? known))
        {
            if (!string.Equals(known, hash, StringComparison.Ordinal))
            {
                return new(EOutcome.Unknown, "Snapshot.BackupMismatch");
            }
            return new(EOutcome.Succeeded);
        }
        ConfigurationPhaseResult backup;
        if (saved is null)
        {
            backup = await catalog.SaveAsync(Record(id, target, value), id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            DurableReceipt? confirmed = await cluster.ConfirmReplicationAsync(id, members, cancellationToken).ConfigureAwait(false);
            backup = new(confirmed?.Outcome ?? EOutcome.Unknown, confirmed?.Reason);
        }
        if (backup.Outcome == EOutcome.Succeeded)
        {
            progress.Backups.Add(id, hash);
            await journal.SaveAsync(progress, CancellationToken.None).ConfigureAwait(false);
        }
        return backup;
    }

    /// <summary>実行結果を確定した後、元の実体の保護を先に解除し、最後に共有の編集保護を外します。</summary>
    /// <returns>解除をすべて確認できたときだけ、保存しておいた実行結果を返します。</returns>
    private async Task<SnapshotRestoreResult> ReleaseAsync(Guid operationId, PeerInfo[] members, CancellationToken cancellationToken = default)
    {
        SnapshotRestoreResult result = progress.BeforeRelease!;
        if (result.OperationId != operationId)
        {
            return new(operationId, EOutcome.Unknown, [], "Snapshot.OperationMismatch");
        }
        bool unconfirmed = false;
        foreach (SnapshotTarget target in progress.Locked)
        {
            PeerInfo? peer = members.FirstOrDefault(member => string.Equals(member.PeerId, target.PeerId, StringComparison.Ordinal));
            if (peer is not null)
            {
                ClusterResponse released = await SendAsync("release", operationId, target, peer, null, cancellationToken).ConfigureAwait(false);
                unconfirmed |= released.Outcome != EOutcome.Succeeded;
            }
            else
            {
                unconfirmed = true;
            }
        }
        if (!unconfirmed)
        {
            ConfigurationPhaseResult released = await protection.ReleaseAsync(operationId, cancellationToken).ConfigureAwait(false);
            unconfirmed = released.Outcome != EOutcome.Succeeded;
        }
        if (unconfirmed)
        {
            return result with { Outcome = EOutcome.Unknown, Reason = "Snapshot.ReleaseUnconfirmed" };
        }
        return result;
    }

    /// <summary>自然欠損により未適用だった対象も開始前状態へ補償します。</summary>
    /// <returns>補償確認。</returns>
    private async Task CompensateAsync(Guid operationId, IReadOnlyList<PeerInfo> members, Dictionary<SnapshotTarget, NodeValue> before, Dictionary<SnapshotTarget, SnapshotTargetResult> results, CancellationToken cancellationToken = default)
    {
        foreach (KeyValuePair<SnapshotTarget, NodeValue> item in before.OrderBy(item => item.Key.Kind == ESnapshotKind.Runtime))
        {
            PeerInfo peer = members.Single(member => string.Equals(member.PeerId, item.Key.PeerId, StringComparison.Ordinal));
            ClusterResponse response = await SendIdentifiedAsync("apply", "compensate", operationId, item.Key, peer, item.Value, cancellationToken).ConfigureAwait(false);
            if (response.Outcome == EOutcome.Succeeded)
            {
                response = await SendIdentifiedAsync("compare", "compensate-compare", operationId, item.Key, peer, item.Value, cancellationToken).ConfigureAwait(false);
            }
            results[item.Key] = results[item.Key] with { Compensation = new ConfigurationPhaseResult(response.Outcome, response.Reason) };
        }
    }

    /// <summary>元操作IDを保ち、各段階だけ別の実行IDにします。</summary>
    /// <returns>対象からの確認。</returns>
    private Task<ClusterResponse> SendAsync(string phase, Guid operationId, SnapshotTarget target, PeerInfo peer, NodeValue? value, CancellationToken cancellationToken = default) => SendIdentifiedAsync(phase, phase, operationId, target, peer, value, cancellationToken);

    /// <summary>補償を適用とは別の一回として識別します。</summary>
    /// <returns>対象からの確認。</returns>
    private Task<ClusterResponse> SendIdentifiedAsync(string phase, string identityPhase, Guid operationId, SnapshotTarget target, PeerInfo peer, NodeValue? value, CancellationToken cancellationToken = default)
    {
        string compare = "compare";
        if (string.Equals(phase, compare, StringComparison.Ordinal))
        {
            identityPhase += Guid.NewGuid().ToString("N");
        }
        return sender.SendAsync(phase, identityPhase, operationId, target, peer, value, cancellationToken);
    }

    /// <summary>当初確認対象を減らして継続しません。</summary>
    /// <returns>全元の実体が通常参加しているか。</returns>
    private bool MembersRemain(IReadOnlyList<PeerInfo> members) => members.All(member => cluster.GetPeers().Any(peer => peer.InstanceId == member.InstanceId && PeerStatusRules.CanParticipate(peer.Status)));

    /// <summary>対象Peerを確認します。</summary>
    /// <returns>通常参加しているPeer。</returns>
    private PeerInfo? FindPeer(string id) => cluster.GetPeers().FirstOrDefault(peer => string.Equals(peer.PeerId, id, StringComparison.Ordinal) && PeerStatusRules.CanParticipate(peer.Status));

    /// <summary>実取得値のスナップショットを作ります。</summary>
    /// <returns>取得記録。</returns>
    private static SnapshotRecord Record(Guid id, SnapshotTarget target, NodeValue value) => new(id.ToString("N"), target.Id, target.PeerId, target.Kind, DateTimeOffset.UtcNow, value.Copy(), ContractJson.Hash(value), target.NodeIds);

    /// <summary>対象と段階を含めて一意化します。</summary>
    /// <returns>同じ操作で一定のID。</returns>
    private static Guid StepId(Guid id, SnapshotTarget target, string phase) => WorkflowStore.PhaseId(id, ContractJson.Hash(new { target, phase }));

}
