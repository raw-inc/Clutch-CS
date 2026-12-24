namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>候補から選んだシェルを、確認したユーザーでのみ開きます。</summary>
/// <param name="Session">既存のシェル作成要求。</param>
/// <param name="Principal">確認した実行主体。</param>
public sealed record TerminalOpen(TerminalRequest Session, TerminalPrincipal Principal);
