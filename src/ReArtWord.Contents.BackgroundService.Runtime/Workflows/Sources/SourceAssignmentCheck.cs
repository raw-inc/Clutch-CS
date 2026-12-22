using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

namespace ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;

/// <summary>担当の照合中に設定が変わっても、古い結果を新しい待ち受けの診断に使わないようにします。</summary>
/// <param name="Plan">照合時の有効版。</param>
/// <param name="Node">PC 選択を使う待ち受けノード。</param>
/// <param name="Assignment">確認済みの担当。確認できなければ null。</param>
/// <param name="ReasonCode">未確定の理由。担当が再起動前の Peer を指す場合も含みます。</param>
public readonly record struct SourceAssignmentCheck(CompiledWorkflow Plan, NodeDefinition Node, SourcePcAssignment? Assignment, string? ReasonCode)
{
    /// <summary>担当の確定とは別に、この Peer で引き継ぎを待っている稼働中の待ち受けです。</summary>
    public Guid? ContinuingSessionId
    {
        get; init;
    }
}
