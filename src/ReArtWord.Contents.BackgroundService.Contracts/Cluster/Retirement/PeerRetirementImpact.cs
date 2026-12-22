namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;

/// <summary>退役しても置換・削除しない設定、または確認を要する操作です。</summary>
/// <param name="PeerId">記録を確認した Peer です。</param>
/// <param name="Kind">設定や処理の種類です。</param>
/// <param name="Key">対象を確認するための識別子です。</param>
/// <param name="Version">確認時の保存版です。</param>
public sealed record PeerRetirementImpact(
    string PeerId,
    string Kind,
    string Key,
    string? Version = null);
