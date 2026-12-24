namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>結果の照会に必要な識別子です。接続許可は画面や監査に出力しません。</summary>
/// <param name="OperationId">操作全体の ID。</param>
/// <param name="RequestId">ピアごとの受付 ID。</param>
/// <param name="Permit">発行した ClientHost が保持する照会用の許可。</param>
public sealed record TerminalRunKey(Guid OperationId, Guid RequestId, Guid Permit);
