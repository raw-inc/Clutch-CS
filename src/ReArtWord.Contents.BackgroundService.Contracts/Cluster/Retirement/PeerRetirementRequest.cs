namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;

/// <summary>確認した構成に限り、到達不能な Peer の退役を要求します。</summary>
/// <param name="OperationId">結果を照会するための操作 ID です。</param>
/// <param name="Target">確認した対象です。</param>
/// <param name="Confirmation">プレビューが返した確認値です。</param>
public sealed record PeerRetirementRequest(
    Guid OperationId,
    PeerRetirementTarget Target,
    string Confirmation);
