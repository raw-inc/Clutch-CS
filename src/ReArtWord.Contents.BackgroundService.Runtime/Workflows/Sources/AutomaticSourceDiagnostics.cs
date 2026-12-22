using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Runtime.Cluster;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Observability;

namespace ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;

/// <summary>セッションがない間も、担当 PC を確認できていない自動待ち受けを追跡します。</summary>
internal sealed class AutomaticSourceDiagnostics(IPeerDirectory peers, NodeRegistry registry, TimeProvider clock, IWorkflowLog? log)
{
    /// <summary>照合中の中間状態は公開せず、一巡分の結果をまとめて差し替えます。</summary>
    private sealed record Snapshot(Dictionary<(string Workflow, string Node), AutomaticSourceProblem> Pending);
    private Snapshot snapshot = new([]);

    /// <summary>管理 API からは、直近の巡回で確認した問題だけを参照します。</summary>
    internal IReadOnlyCollection<AutomaticSourceProblem> Problems => Volatile.Read(ref snapshot).Pending.Values;

    /// <summary>担当照合と開始・停止を終えた巡回だけが状態を更新します。終了履歴からは現在の担当を判定できません。</summary>
    /// <returns>新たな問題、理由の変化、復旧の記録です。</returns>
    internal async Task UpdateAsync(IReadOnlyCollection<SourceAssignmentCheck> checks, SourceSupervisor supervisor,
        IReadOnlyDictionary<(string Workflow, string Node), SourceSession> sessions, CancellationToken cancellationToken = default){
        Dictionary<(string Workflow, string Node), AutomaticSourceProblem> pending = Volatile.Read(ref snapshot).Pending;
        if (pending.Count == 0 && !checks.Any(check => check.ReasonCode is not null || check.ContinuingSessionId.HasValue))
        {
            return;
        }
        Dictionary<(string Workflow, string Node), AutomaticSourceProblem> next = [];
        foreach (SourceAssignmentCheck check in checks)
        {
            string workflow = check.Plan.Definition.Id;
            (string Workflow, string Node) key = (workflow, check.Node.Id);
            SourceSession? session = sessions.GetValueOrDefault(key);
            if (!ReferenceEquals(supervisor.GetEffective(workflow), check.Plan) || !SourceSelection.CanStartAutomatically(check.Plan)
                || !SourceSelection.Automatic(check.Plan, check.Node, registry.Find(check.Node.Type)) || session?.HumanStopped == true
                || session is { RestartRequested: false, Info.Status.State: ESourceState.Completed })
            {
                continue;
            }
            AutomaticSourceProblem? previous = pending.GetValueOrDefault(key);
            string? reason = check.ReasonCode;
            if (check.ContinuingSessionId is { } active && session?.Request.Id == active
                && session.IsListening(check.Plan.PcSelectionRevisions?.GetValueOrDefault(check.Node.Id)))
            {
                reason = AutomaticSourceProblem.HandoffListening;
            }
            if (reason is null)
            {
                if (previous is null || check.Assignment is null)
                {
                    continue;
                }

                // 受信を保留する設定では後任の起動を照会しないため、共通のログには担当の確定だけを記録します。
                if (!check.Assignment.Targets.Any(peer => peer.InstanceId == peers.LocalInstanceId))
                {
                    await RecordAsync(previous, "source.assignedElsewhere", cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (session is { Info.Status.State: ESourceState.Listening, Stop.IsCancellationRequested: false, Completion.IsCompleted: false })
                {
                    string resumed = previous.IsContinuing ? "source.assignmentReconfirmed"
                                                           : "source.listeningResumed";
                    await RecordAsync(previous, resumed, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                reason = "source.awaitingListener";
            }
            if (previous is not null && string.Equals(previous.ReasonCode, reason, StringComparison.Ordinal))
            {
                next[key] = previous;
                continue;
            }
            AutomaticSourceProblem problem = new(workflow, check.Node.Id, reason);
            next[key] = problem;
            await RecordAsync(problem, null, cancellationToken).ConfigureAwait(false);
        }
        Volatile.Write(ref snapshot, new(next));
    }

    /// <summary>復旧時にも直前の理由を残し、ログの保存失敗で受信処理を止めないようにします。</summary>
    /// <returns>共通ログへの記録です。</returns>
    private ValueTask RecordAsync(AutomaticSourceProblem problem, string? recovery, CancellationToken cancellationToken = default)
    {
        string reasonCode = recovery ?? problem.ReasonCode;
        string message = reasonCode switch
        {
            "source.assignmentExpired" => "担当 PC の確定履歴が期限切れのため、自動待ち受けを開始できません。",
            "source.assignmentUnconfirmed" => "担当 PC の確定結果を確認できないため、自動待ち受けを保留しています。",
            "source.assignmentConflict" => "担当 PC の記録が競合しているため、自動待ち受けを保留しています。",
            _ when string.Equals(reasonCode, AutomaticSourceProblem.HandoffListening, StringComparison.Ordinal) => "担当 PC の確認中も受信を続けています。一時的にほかの PC でも受信することがあります。",
            "source.assignmentReconfirmed" => "この PC が引き続き受信を担当します。",
            "source.assignmentMembership" => "参加中の Peer で担当 PC を確認できないため、自動待ち受けを保留しています。",
            "source.assignmentStale" => "担当の記録が再起動前の Peer を指しているため、自動待ち受けを保留しています。",
            "source.assignmentPending" => "自動待ち受けを担当する PC がまだ決まっていません。",
            "source.pcUnavailable" => "自動待ち受けの条件に合う PC が利用できません。",
            "source.assignmentSaveFailed" => "担当 PC の保存を確認できないため、自動待ち受けを保留しています。",
            "source.awaitingListener" => "担当はこの PC に決まりましたが、待ち受けの開始はまだ確認できていません。",
            "source.assignedElsewhere" => "自動待ち受けの担当が別の PC に決まりました。",
            "source.listeningResumed" => "この PC で自動待ち受けを再開しました。",
            _ => "担当 PC の確認中にエラーが発生したため、自動待ち受けを保留しています。",
        };
        string level = recovery is null ? "WARN"
                                        : "INFO";
        string? previousReasonCode = recovery is null ? null
                                                      : problem.ReasonCode;
        return WorkflowLogBoundary.WriteAsync(log, new WorkflowLogEntry(Guid.NewGuid(), clock.GetUtcNow(), level,
            peers.LocalPeerId, message, problem.WorkflowId, problem.NodeId,
            Data: NodeValue.FromObject(new { reasonCode, previousReasonCode })), cancellationToken);
    }
}
