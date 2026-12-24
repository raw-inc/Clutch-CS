namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>起動要求の返答です。入力と接続の許可は受付時だけ発行します。</summary>
/// <param name="Result">受付または終了結果。</param>
/// <param name="Input">パイプ入力の一回限りの接続先。</param>
/// <param name="Owner">新しい共有端末の所有者。</param>
public sealed record TerminalStarted(TerminalCompletion Result, TerminalTicket? Input = null, Guid? Owner = null);
