using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>参加通知と担当の確定が前後しても、一度だけの確認信号を早く送らないための試験です。</summary>
public sealed class RestartListenerWindowTests
{
    /// <summary>ポートは開いたままでも、合流した一台を含まない旧担当では次の入力を受け付けません。</summary>
    [Fact]
    public void ListeningBeforeTheLastPeerJoinedDoesNotConfirmTheAssignment()
    {
        PeerInfo[] members = Members();
        SourceExecutionInfo listener = Listener(members[0]);
        SourcePcAssignment saved = Assignment(members);
        Assert.False(RestartListenerWindow.Covers(saved with { ConfirmedPeers = members[..^1] }, listener, members));
        Assert.False(RestartListenerWindow.Covers(saved with { ConfirmedPeers = [.. members[..^1], members[0]] }, listener, members));
        Assert.True(RestartListenerWindow.Covers(saved, listener, members.Reverse().ToArray()));
    }

    /// <summary>台数と名前が同じでも、再起動した実体や別の PC の待受を旧担当と取り違えません。</summary>
    [Fact]
    public void ReplacedInstancesAndOtherListenersDoNotCountAsTheCurrentTarget()
    {
        PeerInfo[] members = Members();
        SourceExecutionInfo listener = Listener(members[0]);
        SourcePcAssignment saved = Assignment(members);
        PeerInfo replacement = members[^1] with { InstanceId = Guid.NewGuid() };
        Assert.False(RestartListenerWindow.Covers(saved, listener, [.. members[..^1], replacement]));
        Assert.False(RestartListenerWindow.Covers(saved, listener with { PeerInstanceId = Guid.NewGuid() }, members));
        Assert.False(RestartListenerWindow.Covers(saved, Listener(members[1]), members));
        Assert.False(RestartListenerWindow.Covers(saved with { Targets = [members[0] with { HostId = "replacement" }] }, listener, members));
        Assert.False(RestartListenerWindow.Covers(saved with { Targets = [members[0], members[1]] }, listener, members));
    }

    /// <summary>受信担当でない Peer の診断も確認し、別のワークフローや入力の問題は区別します。</summary>
    [Fact]
    public void OnlyProblemsForTheProbedInputBlockTheSignal()
    {
        AutomaticSourceProblem pending = new("chaos-source", "receive", "source.assignmentMembership");
        Assert.True(RestartListenerWindow.Pending([pending]));
        Assert.True(RestartListenerWindow.Pending([pending with { ReasonCode = "source.assignmentUnconfirmed" }]));
        Assert.False(RestartListenerWindow.Pending([pending with { WorkflowId = "other" }, pending with { NodeId = "other" }]));
    }

    /// <summary>担当、セッション、Coordinator の変更や確認不能を挟んだ場合は改めて3回の一致を求めます。</summary>
    [Fact]
    public void ThreeConsecutiveConfirmationsMustDescribeTheSameListener()
    {
        RestartListenerWindow.Confirmation first = new("p0", Guid.NewGuid(), Guid.NewGuid());
        foreach (RestartListenerWindow.Confirmation? next in new RestartListenerWindow.Confirmation?[]
            { null, first with { Session = Guid.NewGuid() }, first with { Operation = Guid.NewGuid() }, first with { Coordinator = "p1" } })
        {
            RestartListenerWindow window = new();
            Assert.False(window.Observe(first));
            Assert.False(window.Observe(first));
            Assert.False(window.Observe(next));
            if (next is null)
            {
                Assert.False(window.Observe(first));
            }
            Assert.False(window.Observe(next ?? first));
            Assert.True(window.Observe(next ?? first));
        }
    }

    /// <summary>実 Core の再起動試験と同じ7台の参加状態を作ります。</summary>
    /// <returns>全台が Ready になったときの実体です。</returns>
    private static PeerInfo[] Members() => Enumerable.Range(0, 7).Select(index => new PeerInfo(
        $"p{index}", Guid.NewGuid(), $"host-{index}", "127.0.0.1", 12345, EPeerStatus.Ready, 1, null, DateTimeOffset.UnixEpoch)).ToArray();

    /// <summary>先頭の Peer を単一の入力担当にします。</summary>
    /// <returns>7台で共有する担当です。</returns>
    private static SourcePcAssignment Assignment(PeerInfo[] members)
        => new(Guid.NewGuid(), "chaos-source", "receive", new string('a', 64), [members[0]],
            new(DateTimeOffset.UnixEpoch, members.Select(member => member.HostId).ToArray(), []), members);

    /// <summary>指定した実体でポートが開いている状態を作ります。</summary>
    /// <returns>状態照会で得られる待受です。</returns>
    private static SourceExecutionInfo Listener(PeerInfo member)
        => new(Guid.NewGuid(), "chaos-source", "receive", member.PeerId, "version", DateTimeOffset.UnixEpoch,
            new(ESourceState.Listening), PeerInstanceId: member.InstanceId);
}
