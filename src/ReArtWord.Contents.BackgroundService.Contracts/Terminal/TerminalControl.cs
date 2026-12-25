namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>確認後に別の接続やセッションへ操作が及ばないようにする指定です。</summary>
/// <param name="SessionId">共有セッション。</param>
/// <param name="StartedAt">対象の開始時刻。</param>
/// <param name="ExpectedOwner">確認した所有者。</param>
/// <param name="ConnectionId">確認した接続世代。</param>
/// <param name="Owner">引継ぎ先の所有者。</param>
/// <param name="Action">attach、detach、close のいずれか。</param>
/// <param name="Principal">確認した実行ユーザー。</param>
public sealed record TerminalControl(Guid SessionId, DateTimeOffset StartedAt, Guid ExpectedOwner, Guid? ConnectionId, Guid Owner, string Action,
    TerminalPrincipal Principal);
