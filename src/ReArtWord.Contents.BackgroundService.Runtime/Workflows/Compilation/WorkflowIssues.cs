using ReArtWord.Contents.BackgroundService.Contracts.Configuration;

namespace ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

/// <summary>ワークフローの検証で、同時に見つかった問題を検出順に記録します。</summary>
internal static class WorkflowIssues
{
    /// <summary>検証に失敗した項目だけ診断を生成します。</summary>
    internal static void AddIf(List<ValidationIssue> issues, bool invalid, string code, string message, string nodeId, string? path = null)
    {
        if (invalid)
        {
            issues.Add(new(code, message, nodeId, path));
        }
    }
}
