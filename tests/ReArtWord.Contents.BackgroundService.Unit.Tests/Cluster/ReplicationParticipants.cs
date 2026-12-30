using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>複製先を指定する試験で、各 Peer が同じ実体を参加中と認識していることを確認します。</summary>
internal static class ReplicationParticipants
{
    /// <summary>試験で起動した実体を照合し、再取得による参加者の入れ替わりを防ぎます。</summary>
    /// <returns>全員の認識が一致したときに、先頭の Peer が観測した複製先です。</returns>
    internal static async Task<PeerInfo[]> WaitAsync(IReadOnlyList<PeerCluster> peers, bool requireCoordinator = false, CancellationToken cancellationToken = default)
    {
        HashSet<(string PeerId, string HostId, Guid InstanceId)> expected = peers.Select(peer => peer.GetPeers().Single(item => item.InstanceId == peer.LocalInstanceId))
            .Select(item => (item.PeerId, item.HostId, item.InstanceId)).ToHashSet();
        PeerInfo[][] ReadMembers() => peers.Select(peer => peer.GetPeers().Where(item => item.Status == EPeerStatus.Ready).ToArray()).ToArray();
        PeerInfo[][] views = ReadMembers();
        while (requireCoordinator && peers[0].CoordinatorId is null
            || views.Any(view => view.Length != peers.Count || !expected.SetEquals(view.Select(item => (item.PeerId, item.HostId, item.InstanceId)))))
        {
            try
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Assert.Fail($"複製に必要な参加状態を確認できませんでした。{Environment.NewLine}{Describe(peers)}");
            }
            views = ReadMembers();
        }
        return views[0];
    }

    /// <summary>同名で再参加した実体を見分けられるよう、観測元ごとに参加状態を残します。</summary>
    /// <returns>各 Peer から見た参加者と状態です。</returns>
    internal static string Describe(IEnumerable<PeerCluster> peers) => string.Join(Environment.NewLine, peers.Select(peer =>
        $"{peer.LocalPeerId} (Coordinator: {peer.CoordinatorId ?? "-"}) => " + string.Join(", ", peer.GetPeers().Select(item => $"{item.PeerId}/{item.HostId}/{item.InstanceId:N}: {item.Status}"))));
}
