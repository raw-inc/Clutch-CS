namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster;

/// <summary>最後に同期を確認できなかった相手と、その時点の実体を示します。</summary>
/// <param name="PeerId">同期相手の Peer ID。</param>
/// <param name="InstanceId">失敗した通信で確認対象となった起動実体。</param>
/// <param name="Reason">同期を確認できなかった理由コード。</param>
public sealed record PeerSynchronizationFailure(string PeerId, Guid InstanceId, string Reason);
