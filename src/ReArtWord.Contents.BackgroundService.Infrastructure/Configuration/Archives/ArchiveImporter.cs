using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Archives;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Archives;

/// <summary>設定を一括復元し、参加ピアへの反映を確認してからログを取り込みます。</summary>
internal sealed class ArchiveImporter(IDurableRepository repository, PeerCluster cluster, WorkflowStore workflows,
    ClusterConfigurationStore operational, WorkflowLogService log)
{
    private readonly ArchiveProtection evidence = new(repository, cluster);
    private readonly ClusterArchiveState state = new(cluster, workflows, operational);

    /// <summary>各ピアの保存版と有効版を比較するため、設定のハッシュを返す照会を登録します。</summary>
    internal void Register()
    {
        cluster.RegisterInspection(ArchiveProtection.Inspection, evidence.InspectAsync);
        cluster.RegisterInspection("archive.fingerprint", async (_, token) => new(EOutcome.Succeeded,
            NodeValue.FromObject(ClusterArchiveState.Fingerprint(await state.CaptureAsync(cancellationToken: token).ConfigureAwait(false)))));
    }

    /// <summary>アーカイブを検証し、変更されるWFと確認トークンを含む復元計画を作成します。</summary>
    /// <returns>復元の開始時に使用する計画。</returns>
    internal async Task<ArchiveImportPlan> PreviewAsync(ArchivePreviewRequest request, ArchiveWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }
        ArchiveTransfer file = await workspace.VerifyAsync(request.OperationId, cancellationToken).ConfigureAwait(false);
        (ClusterArchiveConfiguration incoming, long logs) = await ClusterArchiveFile.InspectAsync(workspace.FileFor(request.OperationId, "archive.zip"), cancellationToken).ConfigureAwait(false);
        PeerInfo[] members = await ReadyMembersAsync(cancellationToken).ConfigureAwait(false);
        ClusterArchiveConfiguration before = await state.CaptureAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        ClusterArchiveConfiguration desired = ClusterArchiveState.Desired(before, incoming, request.Mode);
        IReadOnlyList<ValidationIssue> issues = await state.ValidateAsync(incoming, desired, cancellationToken).ConfigureAwait(false);
        if (issues.Count != 0)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, issues.Select(issue => issue.Code + ": " + issue.Message)));
        }
        HashSet<string> current = before.Workflows.Select(item => item.Saved.Definition.Id).ToHashSet(StringComparer.Ordinal);
        string[] imported = incoming.Workflows.Select(item => item.Saved.Definition.Id).Order(StringComparer.Ordinal).ToArray();
        string[] deleted = [];
        if (request.Mode == EArchiveImportMode.Replace)
        {
            deleted = current.Except(imported, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        string confirmation = ContractJson.Hash(new { file.Sha256, Before = ClusterArchiveState.Fingerprint(before), request.Mode,
            Members = members.Select(member => new { member.PeerId, member.InstanceId }) });

        ArchiveImportPreview preview = new(request.OperationId, confirmation, request.Mode, incoming.ClusterId, incoming.PeerId,
            incoming.CapturedAt, imported.Where(id => !current.Contains(id)).ToArray(), imported.Where(current.Contains).ToArray(), deleted, logs);
        return new(preview, file, before, incoming, members) { IdentityFormat = EDerivedIdFormat.Uuid8 };
    }

    /// <summary>事前確認後の変更がないことを確かめ、設定を一つのトランザクションで復元します。</summary>
    /// <returns>設定の保存・反映・ログ取り込みの各結果。</returns>
    internal async Task<ArchiveOperationResult> ApplyAsync(ArchiveImportPlan plan, ArchiveWorkspace workspace,
        Func<ArchiveOperationResult, CancellationToken, Task> save, CancellationToken cancellationToken = default){
        using DerivedIdentityScope identities = new(plan.IdentityFormat);
        Guid id = plan.Preview.OperationId;
        ArchiveTransfer file = await workspace.VerifyAsync(id, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(file.Sha256, plan.File.Sha256, StringComparison.Ordinal)
            || !string.Equals(ClusterArchiveState.Fingerprint(await state.CaptureAsync(cancellationToken: cancellationToken).ConfigureAwait(false)), ClusterArchiveState.Fingerprint(plan.Before), StringComparison.Ordinal))
        {
            return new(id, "preflight", true, EOutcome.NotExecuted, "Archive.PreviewChanged");
        }
        PeerInfo[] current = await ReadyMembersAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Select(peer => peer.InstanceId).SequenceEqual(plan.Members.Select(peer => peer.InstanceId)))
        {
            return new(id, "preflight", true, EOutcome.NotExecuted, "Archive.ParticipantsChanged");
        }
        SnapshotEditProtection protection = new(repository, cluster);
        SnapshotEditLock[] desired = ArchiveProtection.Desired(plan);
        await save(new(id, "protecting", false, EOutcome.Unknown), cancellationToken).ConfigureAwait(false);
        ConfigurationPhaseResult locked = await protection.AcquireAsync(id, desired, cancellationToken).ConfigureAwait(false);
        if (locked.Outcome != EOutcome.Succeeded)
        {
            return new(id, "protecting", true, locked.Outcome, locked.Reason);
        }
        if (!string.Equals(ClusterArchiveState.Fingerprint(await state.CaptureAsync(cancellationToken: cancellationToken).ConfigureAwait(false)), ClusterArchiveState.Fingerprint(plan.Before), StringComparison.Ordinal))
        {
            ArchiveStepResult[] stopped = [new("configuration", EOutcome.NotExecuted, "Archive.PreviewChanged")];
            ConfigurationPhaseResult unlocked = await evidence.ReleaseAsync(plan, stopped, save, cancellationToken).ConfigureAwait(false);
            if (unlocked.Outcome != EOutcome.Succeeded)
            {
                return new(id, "releasing", true, EOutcome.Unknown, unlocked.Reason, Steps: stopped);
            }
            return new(id, "preflight", true, EOutcome.NotExecuted, "Archive.PreviewChanged");
        }
        IReadOnlyList<DurableMutation> mutations = await new ClusterArchiveMutations(repository, cluster).CreateAsync(id, plan.Before, plan.Incoming, plan.Preview.Mode, cancellationToken).ConfigureAwait(false);
        await save(new(id, "applying", false, EOutcome.Unknown), cancellationToken).ConfigureAwait(false);
        DurableReceipt receipt = await cluster.ReplicateFixedAsync(CommitId(id), mutations, plan.Members, cancellationToken).ConfigureAwait(false);
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            if (receipt.Outcome != EOutcome.Unknown)
            {
                ConfigurationPhaseResult unlocked = await evidence.ReleaseAsync(plan, [new("configuration", receipt.Outcome, receipt.Reason)], save, cancellationToken).ConfigureAwait(false);
                if (unlocked.Outcome != EOutcome.Succeeded)
                {
                    return new(id, "releasing", true, EOutcome.Unknown, unlocked.Reason, Steps: [new("configuration", receipt.Outcome, receipt.Reason)]);
                }
            }
            return new(id, "configuration", true, receipt.Outcome, receipt.Reason, Steps: [new("configuration", receipt.Outcome, receipt.Reason)]);
        }
        await save(new(id, "confirming", false, EOutcome.Unknown, Steps: [new("configuration", EOutcome.Succeeded)]), cancellationToken).ConfigureAwait(false);
        if (!await ConfirmAsync(plan, cancellationToken).ConfigureAwait(false))
        {
            return new(id, "confirming", true, EOutcome.Unknown, "Archive.ActivationUnconfirmed", Steps: [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Unknown)]);
        }

        List<ArchiveStepResult> steps = [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Succeeded)];
        ConfigurationPhaseResult released = await evidence.ReleaseAsync(plan, steps, save, cancellationToken).ConfigureAwait(false);
        if (released.Outcome != EOutcome.Succeeded)
        {
            return new(id, "releasing", true, EOutcome.Unknown, released.Reason, Steps: [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Succeeded)]);
        }
        if (plan.Incoming.IncludesLogs)
        {
            await save(new(id, "logs", false, EOutcome.Unknown, Steps: [.. steps, new("logs", EOutcome.Unknown)]), cancellationToken).ConfigureAwait(false);
            await foreach (IReadOnlyList<Contracts.Observability.Logging.WorkflowLogEntry> page in ClusterArchiveFile.ReadLogsAsync(workspace.FileFor(id, "archive.zip"), cancellationToken).ConfigureAwait(false))
            {
                await log.RestoreArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            }
            steps.Add(new("logs", EOutcome.Succeeded));
        }
        return new(id, "completed", true, EOutcome.Succeeded, Steps: steps);
    }

    /// <summary>中断した復元の結果を再確認します。設定やログは再度書き込みません。</summary>
    /// <returns>再確認後の復元結果。</returns>
    internal async Task<ArchiveOperationResult> ReconcileAsync(ArchiveImportPlan plan, ArchiveOperationResult previous,
        Func<ArchiveOperationResult, CancellationToken, Task> save, CancellationToken cancellationToken = default){
        using DerivedIdentityScope identities = new(plan.IdentityFormat);
        Guid id = plan.Preview.OperationId;
        string protecting = "protecting", releasing = "releasing", logs = "logs";
        ArchiveStepResult? saved = previous.Steps?.FirstOrDefault(step => step.Target is "configuration");
        bool activated = previous.Steps?.Any(step => step.Target is "activation" && step.Outcome == EOutcome.Succeeded) == true;
        if (saved?.Outcome == EOutcome.Succeeded && activated && string.Equals(previous.Stage, logs, StringComparison.Ordinal))
        {
            return Completion(plan, previous);
        }
        if (string.Equals(previous.Stage, releasing, StringComparison.Ordinal) && saved is not null && saved.Outcome != EOutcome.Unknown
            && (saved.Outcome != EOutcome.Succeeded || activated))
        {
            return await FinishAsync(plan, previous, saved, save, cancellationToken).ConfigureAwait(false);
        }

        bool before = string.Equals(previous.Stage, protecting, StringComparison.Ordinal);
        Guid phase = before ? WorkflowStore.PhaseId(id, "edit-lock")
                            : CommitId(id);
        DurableReceipt? receipt = await cluster.ConfirmReplicationAsync(phase, plan.Members, cancellationToken).ConfigureAwait(false);
        bool retired = receipt is null || string.Equals(receipt.Reason, RepositoryHistoryGuard.ExpiredReason, StringComparison.Ordinal);
        if (retired)
        {
            if (!await evidence.ConfirmAsync(plan, phase, cancellationToken).ConfigureAwait(false))
            {
                return Unconfirmed(previous, before);
            }
        }
        else if (receipt!.Outcome == EOutcome.Unknown || receipt.OperationId != phase || before && receipt.Outcome != EOutcome.Succeeded)
        {
            return Unconfirmed(previous, before);
        }

        ArchiveStepResult configuration = new("configuration", EOutcome.Succeeded);
        if (before)
        {
            configuration = new("configuration", EOutcome.NotExecuted, "Archive.StoppedBeforeApply");
        }
        else if (!retired && receipt!.Outcome != EOutcome.Succeeded)
        {
            configuration = new("configuration", receipt.Outcome, receipt.Reason);
        }
        else if (!await ConfirmAsync(plan, cancellationToken).ConfigureAwait(false))
        {
            return new(id, "confirming", true, EOutcome.Unknown, "Archive.ActivationUnconfirmed", Steps: [configuration, new("activation", EOutcome.Unknown)]);
        }
        return await FinishAsync(plan, previous, configuration, save, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>結果の根拠がないときは、どの段階の確認が必要かを残します。</summary>
    /// <returns>保護を維持したまま再照会できる結果です。</returns>
    private static ArchiveOperationResult Unconfirmed(ArchiveOperationResult previous, bool before)
    {
        string reason = before ? "Archive.ProtectionUnconfirmed"
                               : "Archive.ConfigurationUnconfirmed";
        return previous with { Completed = true, Outcome = EOutcome.Unknown, Reason = reason };
    }

    /// <summary>設定の処理結果を保持したまま、保護の解除だけを再開できるようにします。</summary>
    /// <returns>未実施、反映済み、保護解除待ちを区別した結果です。</returns>
    private async Task<ArchiveOperationResult> FinishAsync(ArchiveImportPlan plan, ArchiveOperationResult previous, ArchiveStepResult configuration,
        Func<ArchiveOperationResult, CancellationToken, Task> save, CancellationToken cancellationToken = default){
        List<ArchiveStepResult> steps = [configuration];
        if (configuration.Outcome == EOutcome.Succeeded)
        {
            steps.Add(new("activation", EOutcome.Succeeded));
        }
        ConfigurationPhaseResult released = await evidence.ReleaseAsync(plan, steps, save, cancellationToken).ConfigureAwait(false);
        if (released.Outcome != EOutcome.Succeeded)
        {
            return new(previous.OperationId, "releasing", true, EOutcome.Unknown, released.Reason, Steps: steps);
        }
        if (configuration.Outcome != EOutcome.Succeeded)
        {
            string stage = configuration.Outcome == EOutcome.NotExecuted ? "preflight"
                                                                         : "configuration";
            return new(previous.OperationId, stage, true, configuration.Outcome, configuration.Reason, Steps: steps);
        }
        return Completion(plan, previous);
    }

    /// <summary>ログの一部だけが取り込まれた可能性があるため、設定の成功だけでログの成功を推測しません。</summary>
    /// <returns>ログの再投入を行わずに確定できる各段階の結果です。</returns>
    private static ArchiveOperationResult Completion(ArchiveImportPlan plan, ArchiveOperationResult previous)
    {
        List<ArchiveStepResult> steps = [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Succeeded)];
        if (plan.Incoming.IncludesLogs)
        {
            ArchiveStepResult logs = previous.Steps?.FirstOrDefault(step => step.Target is "logs") ?? new("logs", EOutcome.NotExecuted);
            steps.Add(logs);
            if (logs.Outcome != EOutcome.Succeeded)
            {
                return new(plan.Preview.OperationId, "logs", true, EOutcome.Unknown, "Archive.LogRestoreUnconfirmed", Steps: steps);
            }
        }
        return new(plan.Preview.OperationId, "completed", true, EOutcome.Succeeded, Steps: steps);
    }

    /// <summary>復元計画に記録した全ピアへ、設定が反映されたか確認します。</summary>
    /// <returns>保存版と有効版が復元計画に一致した場合はtrue。</returns>
    private async Task<bool> ConfirmAsync(ArchiveImportPlan plan, CancellationToken cancellationToken = default)
    {
        string expected = ClusterArchiveState.Fingerprint(ClusterArchiveState.Desired(plan.Before, plan.Incoming, plan.Preview.Mode));
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                await operational.ReconcileAsync(timeout.Token).ConfigureAwait(false);
                await workflows.ReconcileActivationAsync(timeout.Token).ConfigureAwait(false);
                bool matched = true;
                foreach (PeerInfo original in plan.Members)
                {
                    PeerInfo? member = evidence.Current(original);
                    if (member is null)
                    {
                        return false;
                    }
                    ClusterResponse response = await cluster.InspectAsync(new(Guid.NewGuid(), "archive.fingerprint", member.PeerId, member.InstanceId,
                        DateTimeOffset.UtcNow.AddSeconds(3), NodeValue.Null), timeout.Token).ConfigureAwait(false);
                    matched &= response.Outcome == EOutcome.Succeeded && string.Equals(response.Value?.GetString(), expected, StringComparison.Ordinal);
                }
                if (matched)
                {
                    return true;
                }
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        return false;
    }

    /// <summary>全参加ピアがReadyで、設定の競合がないことを確認します。</summary>
    /// <returns>復元に参加するピアの一覧。</returns>
    private async Task<PeerInfo[]> ReadyMembersAsync(CancellationToken cancellationToken = default)
    {
        PeerInfo[] members = cluster.GetPeers().OrderBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
        if (cluster.IsDetached || members.Length == 0 || members.Any(peer => peer.Status != EPeerStatus.Ready))
        {
            throw new InvalidOperationException("All cluster members must be Ready before importing an archive.");
        }
        foreach (string scope in new[] { "workflows", "workflow.activation", ClusterConfigurationStore.SavedScope, ClusterConfigurationStore.ActivationScope })
        {
            if ((await repository.GetConflictsAsync(scope, cancellationToken).ConfigureAwait(false)).Count != 0)
            {
                throw new InvalidOperationException("Resolve configuration conflicts before importing an archive.");
            }
        }
        return members;
    }

    /// <summary>復元の操作IDから、設定保存に使用するトランザクションIDを生成します。</summary>
    /// <returns>設定保存のトランザクションID。</returns>
    private static Guid CommitId(Guid operation) => WorkflowStore.PhaseId(operation, "archive.commit");
}
