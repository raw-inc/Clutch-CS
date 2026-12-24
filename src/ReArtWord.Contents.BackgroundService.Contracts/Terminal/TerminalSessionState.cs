namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>入力所有者と現在の接続、アプリの終了を区別します。</summary>
/// <param name="Session">Web と共有する端末。</param>
/// <param name="ConnectionId">現在の接続世代。未接続なら null。</param>
/// <param name="ProcessExitCode">確認した終了コード。</param>
/// <param name="FinishedAt">終了を確認した日時。</param>
/// <param name="Principal">開始時の実行ユーザー。</param>
public sealed record TerminalSessionState(TerminalView Session, Guid? ConnectionId, int? ProcessExitCode, DateTimeOffset? FinishedAt, TerminalPrincipal? Principal);
