namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;

/// <summary>退役するクラスタと、最後に観測した Peer を識別します。</summary>
/// <param name="ClusterId">対象クラスタです。</param>
/// <param name="PeerId">再使用しない Peer ID です。</param>
/// <param name="HostId">対象 PC を取り違えないための Host ID です。</param>
/// <param name="InstanceId">プレビュー時に確認した最後の起動実体です。</param>
public sealed record PeerRetirementTarget(
    string ClusterId,
    string PeerId,
    string HostId,
    Guid InstanceId);
