using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>非対話アプリの起動と追跡を CLI の接続寿命から分離します。</summary>
internal sealed class TerminalBatches(TerminalPeers peers, TerminalLedger ledger, IHostApplicationLifetime lifetime)
{
    private readonly Lock sync = new();
    private readonly List<Task> workers = [];

    /// <summary>計画の対象は今回検出済みのピアに固定します。</summary>
    /// <returns>利用者が確認する対象と実行条件です。</returns>
    internal async Task<TerminalReply> PreviewAsync(TerminalCommand command, string actor, CancellationToken cancellationToken = default)
    {
        (int detected, TerminalTarget[] targets) = peers.Select(command);
        await VerifyAsync(targets, command.Privilege, cancellationToken).ConfigureAwait(false);
        TerminalPlan plan = ledger.Prepare(command, actor, targets);
        var hosts = targets.GroupBy(target => target.HostId, StringComparer.Ordinal)
            .Select(group => new { hostId = group.Key, executions = group.Count() }).ToArray();
        return TerminalReply.Create(0, new
        {
            planId = plan.Id, clusterId = command.Cluster, createdBy = actor, observedAt = DateTimeOffset.UtcNow, validSeconds = 300,
            detected, excluded = command.Exclude, peerCount = targets.Length, hostCount = hosts.Length, hosts, targets,
            command.Application, command.Parallel, requiresSameHostApproval = hosts.Length != targets.Length,
        });
    }

    /// <summary>全対象を確認した後で一括受付し、CLI が終了しても配送を継続します。</summary>
    /// <returns>初回の受付または元の操作の状態です。</returns>
    internal async Task<TerminalReply> StartAsync(TerminalCommand command, string actor, CancellationToken cancellationToken = default)
    {
        (TerminalOperation? prior, TerminalPlan? candidate) = ledger.Resolve(command, actor);
        if (prior is not null)
        {
            return await StatusAsync(prior.OperationId, command.Cluster, actor, command.Detached, cancellationToken).ConfigureAwait(false);
        }
        TerminalPlan plan = candidate!;
        TerminalTarget[] targets = plan.Targets.ToArray();
        if (!command.AllowSameHost && targets.DistinctBy(target => target.HostId, StringComparer.Ordinal).Count() != targets.Length)
        {
            throw new ArgumentException("Repeated Host. Check executions, then specify --allow-same-host.");
        }
        try
        {
            await VerifyAsync(targets, plan.Command.Privilege, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (TerminalPeers.Unconfirmed(error) && !cancellationToken.IsCancellationRequested)
        {
            // まだ一台にも送信していません。通信断後の結果不明とは区別します。
            return TerminalReply.Create(4, new { command.PlanId, outcome = "notStarted", exitCode = 4, reason = "terminal.planUnconfirmed" },
                "No application started. Check targets and permissions, then run terminal preview again.");
        }
        (TerminalOperation operation, bool owner) = ledger.Accept(command, actor, targets);
        if (owner)
        {
            Track(DistributeAsync(operation, plan.Command, lifetime.ApplicationStopping));
        }
        return await StatusAsync(operation.OperationId, command.Cluster, actor, command.Detached, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>直接起動では、新規に受け付けた場合にのみ入力の接続許可を返します。</summary>
    /// <returns>同じ操作の再照会では、既存の接続を奪いません。</returns>
    internal async Task<(TerminalReply Reply, TerminalStarted? Started, TerminalTarget? Target)> ExecuteAsync(TerminalCommand command, string actor, CancellationToken cancellationToken = default)
    {
        if (ledger.Existing(command, actor) is { } prior)
        {
            return (await StatusAsync(prior.OperationId, command.Cluster, actor, command.Detached, cancellationToken).ConfigureAwait(false), null, null);
        }
        TerminalApplication app = command.Application!;
        TerminalTarget target = await peers.AuthorizeAsync(peers.Select(command).Targets.Single(), command.Privilege, app.Pty, cancellationToken).ConfigureAwait(false);
        (TerminalOperation operation, bool owner) = ledger.Accept(command, actor, [target]);
        TerminalStarted? started = null;
        if (owner)
        {
            try
            {
                started = await DispatchAsync(operation, 0, app, lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            finally
            {
                ledger.Finish(operation.OperationId);
            }
        }
        TerminalReply answer = await StatusAsync(operation.OperationId, command.Cluster, actor, command.Detached, cancellationToken).ConfigureAwait(false);
        return (answer, started, target);
    }

    /// <summary>再起動後も照会だけを行い、送信済みか不明な起動を繰り返しません。</summary>
    /// <returns>個々の対象について確認できた最新の状態です。</returns>
    internal async Task<TerminalReply> StatusAsync(Guid id, string cluster, string actor, bool accepted, CancellationToken cancellationToken = default)
    {
        (TerminalOperation operation, bool active) = ledger.Lookup(id, cluster, actor);
        TerminalResult[] rows = new TerminalResult[operation.Steps.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (index, token) =>
        {
            TerminalStep step = operation.Steps[index];
            TerminalCompletion value = step.Result ?? new("notStarted", Reason: "client.interrupted");
            if (!step.Sent && active && step.Result is null)
            {
                value = new("running", Reason: "client.queued");
            }
            if (step.Sent && !accepted)
            {
                value = await InspectAsync(step, token).ConfigureAwait(false);
                bool unconfirmed = value.Outcome is "unknown";
                bool confirmed = step.Result?.Outcome is "succeeded" or "failed" or "cancelled" or "notStarted";
                bool final = value.Outcome is "succeeded" or "failed" or "cancelled" or "notStarted";
                if (final && !confirmed)
                {
                    Save(operation, index, step, value);
                }
                if (unconfirmed && confirmed)
                {
                    value = step.Result!;
                }
                else if (unconfirmed && active)
                {
                    value = new("running", Reason: "client.confirming");
                }
            }

            // JSON のエスケープが最大 6 倍に膨らんでも、2 ストリームの合計を 12 MiB に収めます。
            rows[index] = step.Row(value, 1024 * 1024 / rows.Length);
        }).ConfigureAwait(false);
        return operation.Report(rows, accepted);
    }

    /// <summary>起動時の要求と現在の実体の両方を照合します。</summary>
    /// <returns>対象ごとの状態です。</returns>
    private async Task<TerminalCompletion> InspectAsync(TerminalStep step, CancellationToken cancellationToken = default)
    {
        try
        {
            return await peers.SendAsync<TerminalCompletion>(step.Target, "terminal.result", step.Key, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (TerminalPeers.Unconfirmed(exception))
        {
            return new("unknown", Reason: "terminal.resultUnconfirmed");
        }
    }

    /// <summary>並列枠は開始要求への応答だけでなく、対象アプリの終了まで確保します。</summary>
    /// <returns>全対象の結果の記録です。</returns>
    private async Task DistributeAsync(TerminalOperation operation, TerminalCommand plan, CancellationToken cancellationToken = default)
    {
        try
        {
            int uncertain = 0;
            ParallelOptions options = new() { MaxDegreeOfParallelism = plan.Parallel, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, operation.Steps.Count), options, async (index, token) =>
            {
                // 実行中の数を確認できないまま次を起動すると、指定した並列数を超える可能性があります。
                if (Volatile.Read(ref uncertain) != 0)
                {
                    Save(operation, index, operation.Steps[index], new("notStarted", Reason: "terminal.parallelLimitUnconfirmed"));
                    return;
                }
                TerminalStarted started = await DispatchAsync(operation, index, plan.Application!, token).ConfigureAwait(false);
                TerminalStep step = ledger.Lookup(operation.OperationId, operation.ClusterId, operation.CreatedBy).Operation.Steps[index];
                TerminalCompletion result = started.Result;
                string unknown = "unknown";
                if (step.Sent && string.Equals(result.Outcome, unknown, StringComparison.Ordinal))
                {
                    result = await InspectAsync(step, token).ConfigureAwait(false);
                }
                string running = "running";
                while (string.Equals(result.Outcome, running, StringComparison.Ordinal))
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                    result = await InspectAsync(step, token).ConfigureAwait(false);
                }
                if (string.Equals(result.Outcome, unknown, StringComparison.Ordinal))
                {
                    Interlocked.Exchange(ref uncertain, 1);
                }
                if (step.Sent)
                {
                    Save(operation, index, step, result);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (TerminalPeers.Unconfirmed(exception))
        {
            // 故障した記録を未受付扱いにはせず、最後に保存できた送信意図から状態を照会します。
        }
        finally
        {
            ledger.Finish(operation.OperationId);
        }
    }

    /// <summary>送信直前の再確認と、送信後に応答を失った場合を区別します。</summary>
    /// <returns>この要求の受付状態です。</returns>
    private async Task<TerminalStarted> DispatchAsync(TerminalOperation operation, int index, TerminalApplication application, CancellationToken cancellationToken = default)
    {
        TerminalStep step = operation.Steps[index];
        TerminalStarted result;
        try
        {
            TerminalPrincipal principal = step.Target.Principal!;
            _ = await peers.AuthorizeAsync(step.Target, principal.Privilege, application.Pty, cancellationToken).ConfigureAwait(false);
            step = step with { Sent = true };
            ledger.Save(operation, index, step);
            TerminalLaunch launch = new(step.Key, operation.CreatedBy, principal, application);
            result = await peers.SendAsync<TerminalStarted>(step.Target, "terminal.execute", launch, false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (TerminalPeers.Unconfirmed(exception) || exception is ArgumentException)
        {
            TerminalCompletion value = step.Sent ? new("unknown", Reason: "terminal.startUnconfirmed")
                                                 : new("notStarted", Reason: "terminal.targetChanged");
            result = new(value);
        }
        Save(operation, index, step, result.Result);
        return result;
    }

    /// <summary>受け取った出力を永続化せず、確認できた終了状態だけを保存します。</summary>
    private void Save(TerminalOperation operation, int index, TerminalStep step, TerminalCompletion value)
    {
        TerminalCompletion summary = value with { Stdout = null, Stderr = null, Truncated = value.Truncated || value.Stdout is not null || value.Stderr is not null };
        ledger.Save(operation, index, step with { Result = summary });
    }

    /// <summary>確認時と開始時のどちらでも全件を検査し、一件でも条件が変われば受け付けません。</summary>
    /// <returns>全件の再確認完了です。</returns>
    private async Task VerifyAsync(TerminalTarget[] targets, string privilege, CancellationToken cancellationToken = default)
    {
        await Parallel.ForEachAsync(Enumerable.Range(0, targets.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (index, token) =>
        {
            targets[index] = await peers.AuthorizeAsync(targets[index], privilege, false, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>終了済みの配送を解放し、常駐終了時に残る処理を追跡します。</summary>
    private void Track(Task task)
    {
        using (sync.EnterScope())
        {
            workers.RemoveAll(item => item.IsCompleted);
            workers.Add(task);
        }
    }

    /// <summary>新しい受付が停止した後、実行中の配送を回収します。</summary>
    /// <returns>受付済みタスクの停止です。</returns>
    internal Task DrainAsync(CancellationToken cancellationToken = default)
    {
        using (sync.EnterScope())
        {
            return Task.WhenAll(workers).WaitAsync(cancellationToken);
        }
    }
}
