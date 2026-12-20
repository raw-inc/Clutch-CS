namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;

/// <summary>完了した入力本文を転送せず、後発の Peer に現在の受付位置の確認結果を渡します。</summary>
/// <param name="Scope">共有するワークフローの受付位置の保存領域です。</param>
/// <param name="Key">タイマーと対象を区別するキーです。</param>
/// <param name="Version">取得した時点の保存版です。</param>
/// <param name="OperationId">位置を進めた元の予約操作です。</param>
/// <param name="ValueHash">その操作で確定した受付位置の内容を照合する値です。</param>
public sealed record ScheduleCursorProof(string Scope, string Key, string Version, Guid OperationId, string ValueHash);
