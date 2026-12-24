namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>コマンドの対象ごとの結果です。</summary>
/// <param name="PeerId">ピア。</param>
/// <param name="HostId">ホスト。</param>
/// <param name="InstanceId">ピアの実体。</param>
/// <param name="RequestId">受付 ID。</param>
/// <param name="Outcome">実行状態。</param>
/// <param name="ProcessExitCode">アプリの終了コード。</param>
/// <param name="Stdout">標準出力。</param>
/// <param name="Stderr">標準エラー出力。</param>
/// <param name="Reason">失敗・未確認の理由。</param>
/// <param name="DurationMs">実行時間（ミリ秒）。</param>
/// <param name="Truncated">出力の欠落。</param>
/// <param name="FinishedAt">終了時刻。</param>
/// <param name="SessionId">共有端末。</param>
/// <param name="Principal">実行権限とアカウント。</param>
public sealed record TerminalResult(string PeerId, string HostId, Guid InstanceId, Guid RequestId, string Outcome, int? ProcessExitCode, string? Stdout,
    string? Stderr, string? Reason, long? DurationMs, bool Truncated, DateTimeOffset? FinishedAt, Guid? SessionId,
    TerminalPrincipal? Principal);
