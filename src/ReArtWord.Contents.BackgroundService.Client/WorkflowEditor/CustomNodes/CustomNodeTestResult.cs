namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>実行した時点のソースとテスト条件に対する実測値です。判定できない場合は Matched を null にします。</summary>
internal sealed record CustomNodeTestResult(string Source, string Conditions, string Peer, DateTimeOffset TestedAt, string Actual, bool? Matched);
