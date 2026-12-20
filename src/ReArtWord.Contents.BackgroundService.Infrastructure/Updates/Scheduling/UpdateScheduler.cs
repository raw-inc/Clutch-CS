using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Runtime.Updates;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Scheduling;

/// <summary>予約の開始意図を先に保存し、不明・再起動後は元IDの照会だけを行います。</summary>
public sealed class UpdateScheduler(UpdateScheduleStore store, IUpdateScheduleLauncher launcher, Func<bool> canStart, TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    /// <summary>予約状態を読めない等の運用診断です。</summary>
    public string? Problem
    {
        get; private set;
    }

    /// <summary>Coreの寿命中だけ予約を監視し、実Updaterの寿命とは分けます。</summary>
    /// <returns>監視停止までの処理です。</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), clock);
        do
        {
            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
                Problem = null;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Data.Common.DbException or InvalidOperationException or System.Text.Json.JsonException)
            {
                Problem = "schedule.stateUnavailable";
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>同時の取消・変更とCASを競合させ、今回開始を所有した予約だけ起動します。</summary>
    /// <returns>一回の期限確認と結果照会です。</returns>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<UpdateScheduleView> views = await store.ListAsync(cancellationToken).ConfigureAwait(false);

        // 次の巡回まで待つと後続の予約が期限を過ぎることがあります。
        // 先に開始した更新の完了を予約に保存できれば、この巡回で次の予約を判定します。
        bool active = false;
        foreach (UpdateScheduleView view in views.Where(item => UpdateScheduleStore.AwaitsResult(item.Schedule.State)))
        {
            if (!await ObserveAsync(view, cancellationToken).ConfigureAwait(false))
            {
                active = true;
            }
        }
        foreach (UpdateScheduleView view in views.Where(item => item.Schedule.State == EUpdateScheduleState.Waiting).Take(128))
        {
            ScheduledUpdate schedule = view.Schedule;
            DateTimeOffset now = clock.GetUtcNow();
            if (now < schedule.Plan.StartAt)
            {
                continue;
            }
            if (schedule.Plan.StartAt.AddSeconds(schedule.Plan.MaximumDelaySeconds) < now)
            {
                await store.WriteAsync(view.Version, schedule with { State = EUpdateScheduleState.Expired, Outcome = EOutcome.NotExecuted, Reason = "schedule.latenessExceeded" }, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (active || !canStart())
            {
                continue;
            }
            UpdateScheduleResult claim = await store.WriteAsync(view.Version, schedule with { State = EUpdateScheduleState.Starting, Outcome = EOutcome.Unknown, Reason = "schedule.startReserved" }, cancellationToken).ConfigureAwait(false);
            if (claim.Outcome != EOutcome.Succeeded || claim.View is null)
            {
                continue;
            }
            ScheduledUpdate next;
            try
            {
                ClusterUpdateStatus update = await launcher.StartScheduledAsync(schedule.Plan.Update, schedule.PeerInstances, cancellationToken).ConfigureAwait(false);
                next = FromStatus(schedule, update);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                next = schedule with { State = EUpdateScheduleState.Unconfirmed, Outcome = EOutcome.Unknown, Reason = "schedule.startUnconfirmedNoReplay" };
            }
            await store.WriteAsync(claim.View.Version, next, cancellationToken).ConfigureAwait(false);
            active = true;
        }
    }

    /// <summary>再起動後も元の更新 ID を照会し、結果が見つからない場合は更新をやり直しません。</summary>
    /// <returns>照合した終端結果を予約に保存できたかどうかです。</returns>
    private async Task<bool> ObserveAsync(UpdateScheduleView view, CancellationToken cancellationToken = default)
    {
        ScheduledUpdate schedule = view.Schedule;
        Guid id = schedule.Plan.Update.OperationId;
        ClusterUpdateStatus? update = await launcher.ReadAsync(id, cancellationToken).ConfigureAwait(false);
        ScheduledUpdate next;
        if (update is null)
        {
            string reason = "schedule.awaitOriginalStatusNoReplay";
            if (await store.IsResultRetiredAsync(id, cancellationToken).ConfigureAwait(false))
            {
                reason = "schedule.originalResultExpired";
            }
            next = schedule with { State = EUpdateScheduleState.Unconfirmed, Outcome = EOutcome.Unknown, Reason = reason };
        }
        else
        {
            next = FromStatus(schedule, update);
        }
        if (string.Equals(ContractJson.Hash(schedule), ContractJson.Hash(next), StringComparison.Ordinal))
        {
            return false;
        }
        UpdateScheduleResult saved = await store.WriteAsync(view.Version, next, cancellationToken).ConfigureAwait(false);
        return saved.Outcome == EOutcome.Succeeded && saved.View?.Schedule.State == EUpdateScheduleState.Completed;
    }

    /// <summary>起動直後の応答と再照会のどちらでも、対象や配布物が異なる結果は採用しません。</summary>
    /// <returns>元の要求に対応する更新状態、または照合できなかった理由です。</returns>
    private static ScheduledUpdate FromStatus(ScheduledUpdate schedule, ClusterUpdateStatus update)
    {
        if (!string.Equals(ContractJson.Hash(update.Request), ContractJson.Hash(schedule.Plan.Update), StringComparison.Ordinal))
        {
            return schedule with { State = EUpdateScheduleState.Unconfirmed, Outcome = EOutcome.Unknown, Reason = "schedule.originalRequestMismatch" };
        }
        EUpdateScheduleState state = update.Completed ? EUpdateScheduleState.Completed
                                                      : EUpdateScheduleState.Running;
        return schedule with { State = state, Outcome = update.Outcome, Update = update, Reason = update.Reason };
    }
}
