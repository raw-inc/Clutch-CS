namespace ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;

/// <summary>未登録と区別し、予約や配送を始めずに呼び出し元へ伝える確認不能の理由です。</summary>
internal sealed class ScheduleStateException : InvalidOperationException
{
    /// <summary>予定入力の確認失敗を通知します。</summary>
    public ScheduleStateException() : this("schedule.inputUnconfirmed")
    {
    }

    /// <summary>操作を開始できなかった理由を指定します。</summary>
    public ScheduleStateException(string reason) : base(reason)
    {
    }

    /// <summary>調査用の例外を保持し、管理状態には理由コードだけを返します。</summary>
    public ScheduleStateException(string reason, Exception innerException) : base(reason, innerException)
    {
    }

    /// <summary>旧版の参加者が揃うまでは、再確定も今回の予約も始めていません。</summary>
    internal bool WaitingForPeers => Message is "schedule.confirmationPeersUnavailable";

    /// <summary>受付前に情報の到着を待っている場合に限り、同じ予定位置を読み直せます。</summary>
    internal bool BeforeReservation => WaitingForPeers || Message is "schedule.historyPending";

    /// <summary>索引と個別入力の問題を区別し、保存内容や例外本文は公開しません。</summary>
    internal string Reason => Message switch
    {
        "schedule.historyPending" or "schedule.confirmationPeersUnavailable" or "schedule.indexConflict" or "schedule.indexUnconfirmed" or "schedule.inputConflict" or "schedule.inputHistoryExpired" => Message,
        _ => "schedule.inputUnconfirmed",
    };
}
