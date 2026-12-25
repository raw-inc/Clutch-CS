namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>個別アプリの状態です。未取得の出力と空の出力を区別します。</summary>
/// <param name="Outcome">notStarted、running、succeeded、failed、unknown または cancelled。</param>
/// <param name="ProcessExitCode">対象アプリの終了コード。</param>
/// <param name="Stdout">保持した標準出力。</param>
/// <param name="Stderr">保持した標準エラー出力。</param>
/// <param name="Reason">起動失敗・確認不能などの理由。</param>
/// <param name="DurationMs">実行時間（ミリ秒）。</param>
/// <param name="Truncated">出力の一部が欠落したか。</param>
/// <param name="FinishedAt">終了を確認した日時。</param>
/// <param name="SessionId">共有端末の ID。</param>
public sealed record TerminalCompletion(string Outcome, int? ProcessExitCode = null, string? Stdout = null, string? Stderr = null, string? Reason = null,
    long? DurationMs = null, bool Truncated = false, DateTimeOffset? FinishedAt = null, Guid? SessionId = null);
