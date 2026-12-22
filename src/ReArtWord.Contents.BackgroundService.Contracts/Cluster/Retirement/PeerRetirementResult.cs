using ReArtWord.Contents.BackgroundService.Contracts.Execution;

namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;

/// <summary>退役操作自体の結果です。過去の処理結果を変更するものではありません。</summary>
/// <param name="OperationId">元の操作 ID です。</param>
/// <param name="Target">確認対象です。</param>
/// <param name="Outcome">退役操作の結果です。</param>
/// <param name="Reason">保留や拒否の理由です。</param>
public sealed record PeerRetirementResult(
    Guid OperationId,
    PeerRetirementTarget? Target,
    EOutcome Outcome,
    string? Reason = null);
