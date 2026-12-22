namespace ReArtWord.Contents.BackgroundService.Contracts.Execution;

/// <summary>PC 選択を使う自動入力の担当が未確定の場合に、待ち受けの保留と受信継続を区別します。</summary>
/// <param name="WorkflowId">有効なワークフローの ID。</param>
/// <param name="NodeId">待ち受けノードの ID。</param>
/// <param name="ReasonCode">担当の確認または受信の再開を待っている理由。</param>
public sealed record AutomaticSourceProblem(string WorkflowId, string NodeId, string ReasonCode)
{
    /// <summary>担当を再確認していますが、この PC での受信は継続しています。</summary>
    public static string HandoffListening => "source.handoffListening";

    /// <summary>待ち受け未確認の表示と、受信を継続している場合の注意表示を区別します。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsContinuing => string.Equals(ReasonCode, HandoffListening, StringComparison.Ordinal);
}
