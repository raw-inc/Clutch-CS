namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>Core が起動直前に照合する要求です。</summary>
/// <param name="Key">固定した操作 ID と受付 ID。</param>
/// <param name="Operator">ClientHost で確認した操作者。</param>
/// <param name="Principal">確認済みの実行ユーザーと権限。</param>
/// <param name="Application">実行対象。</param>
public sealed record TerminalLaunch(TerminalRunKey Key, string Operator, TerminalPrincipal Principal, TerminalApplication Application);
