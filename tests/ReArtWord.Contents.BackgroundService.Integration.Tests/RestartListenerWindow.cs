using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>確認信号を一度だけ送るため、参加実体に対する担当と待受が安定したことを確認します。</summary>
internal sealed class RestartListenerWindow
{
    internal const string Workflow = "chaos-source";
    internal const string Input = "receive";
    private Confirmation? previous;
    private int consecutive;

    /// <summary>担当を再選出した場合や同じ PC で待受を開き直した場合も区別します。</summary>
    internal sealed record Confirmation(string Coordinator, Guid Session, Guid Operation);

    /// <summary>未確定の巡回を挟んだり担当が入れ替わったりしたら、連続確認をやり直します。</summary>
    /// <returns>同じ担当と待受を3回連続で確認できたかどうかです。</returns>
    internal bool Observe(Confirmation? current)
    {
        if (current is null || current != previous)
        {
            consecutive = 0;
        }
        previous = current;
        if (current is not null)
        {
            consecutive++;
        }
        return 3 <= consecutive;
    }

    /// <summary>別の入力の診断で、この試験の確認信号を止めないようにします。</summary>
    /// <returns>検査する待受に未解消の問題があるかどうかです。</returns>
    internal static bool Pending(IEnumerable<AutomaticSourceProblem> problems)
        => problems.Any(problem => problem.WorkflowId is Workflow && problem.NodeId is Input);

    /// <summary>この試験は全台を候補とし、再合流後は担当が決まるまで受信しない設定です。</summary>
    /// <returns>現在の全実体で確認した一台と、実際に待ち受けている実体が一致するかどうかです。</returns>
    internal static bool Covers(SourcePcAssignment assignment, SourceExecutionInfo listener, IReadOnlyList<PeerInfo> members)
    {
        if (!SourcePcAssignments.Valid(assignment, Workflow, Input) || assignment.Targets.Count != 1
            || assignment.ConfirmedPeers.Count != members.Count)
        {
            return false;
        }
        PeerInfo target = assignment.Targets[0];
        return target.InstanceId == listener.PeerInstanceId && string.Equals(target.PeerId, listener.PeerId, StringComparison.Ordinal)
            && members.Any(peer => SameInstance(peer, target))
            && members.All(peer => assignment.ConfirmedPeers.Any(confirmed => SameInstance(peer, confirmed)));
    }

    /// <summary>再起動前の同名 Peer や別の Host を確認済みの実体に含めません。</summary>
    /// <returns>同じ PC の同じ起動実体であるかどうかです。</returns>
    private static bool SameInstance(PeerInfo left, PeerInfo right)
        => left.InstanceId == right.InstanceId && string.Equals(left.PeerId, right.PeerId, StringComparison.Ordinal)
            && string.Equals(left.HostId, right.HostId, StringComparison.Ordinal);
}
