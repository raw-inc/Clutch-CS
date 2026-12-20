namespace ReArtWord.Contents.BackgroundService.Contracts.Execution;

/// <summary>PC 選択を使う自動待ち受けのうち、この Peer が成立を確認できていないものです。</summary>
/// <param name="WorkflowId">有効なワークフローの ID。</param>
/// <param name="NodeId">待ち受けノードの ID。</param>
/// <param name="ReasonCode">担当の確認または受信の再開を待っている理由。</param>
public sealed record AutomaticSourceProblem(string WorkflowId, string NodeId, string ReasonCode);
