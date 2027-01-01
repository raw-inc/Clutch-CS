using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>停止中の入力試験と全員復帰後の確認で許せる状態の境界を固定します。</summary>
public sealed class FailoverParticipationTests
{
    private readonly PeerInfo first = Member("a"), second = Member("b"), stopped = Member("c") with { Status = EPeerStatus.Unavailable };

    /// <summary>同期相手と停止実体が一致する場合だけ、次の入力を送れます。</summary>
    [Fact]
    public void OnlyAStoppedTransfersOwnWarningCanWaitForRejoin()
    {
        FailoverCluster.Observation view = Observed();
        Assert.True(Matches(view));
        Assert.False(Matches(view, survivors: false));
        Assert.True(Matches(view with { Problem = null, Failures = [] }, survivors: false));
        Assert.False(Matches(view with { Failures = [] }));
        Assert.False(Matches(view with { Failures = [view.Failures[0] with { InstanceId = Guid.NewGuid() }] }));
        Assert.False(Matches(view with { Peers = [first, second, stopped with { Status = EPeerStatus.Ready }] }));
        Assert.False(Matches(view with { Peers = [first, second, stopped with { InstanceId = Guid.NewGuid() }] }));
        Assert.False(Matches(view with { Failures = [new(second.PeerId, second.InstanceId, "Sync.TransferUnavailable")] }));
    }

    /// <summary>最新の理由が停止相手の転送失敗でも、競合・確認待ち・現役の相手の未確認を無視しません。</summary>
    [Fact]
    public void OtherProblemsAndStaleMembershipRemainBlocking()
    {
        FailoverCluster.Observation view = Observed();
        Assert.False(Matches(view with { Pending = 1 }));
        Assert.False(Matches(view with { ReadinessProblem = "local.notReady" }));
        Assert.False(Matches(view with { Owner = second.PeerId }));
        Assert.False(Matches(view with { Instance = Guid.NewGuid() }));
        Assert.False(Matches(view with { Peers = [first, second with { InstanceId = Guid.NewGuid() }, stopped] }));
        Assert.False(Matches(view with { Problem = "Sync.Conflict" }));
        Assert.False(Matches(view with { Failures = [new(second.PeerId, second.InstanceId, "Sync.Conflict"), .. view.Failures] }));
        Assert.False(Matches(view with { Failures = [new(second.PeerId, second.InstanceId, "Sync.TransferUnavailable"), .. view.Failures] }));
        Assert.False(Matches(view with { Failures = [new(stopped.PeerId, stopped.InstanceId, "Sync.HashMismatch")] }));
        FailoverCluster.Observation missing = view with { Problem = "Replication.RequiredAcknowledgementMissing", Failures = [] };
        Assert.False(Matches(missing));
        Assert.True(Matches(missing, survivors: false, waiting: true));
        Assert.False(Matches(view, survivors: false, waiting: true));
        Assert.False(Matches(missing with { Id = second.PeerId, Instance = second.InstanceId }, survivors: false, waiting: true));
        Assert.True(FailoverParticipation.VersionsMatch(["one", "one"], 2));
        Assert.False(FailoverParticipation.VersionsMatch(["one", "other"], 2));
        Assert.False(FailoverParticipation.VersionsMatch(["one"], 2));
    }

    /// <summary>停止後も診断は残っているが、現役の二台は同じ構成を認識しています。</summary>
    /// <returns>残存側から直接取得する状態です。</returns>
    private FailoverCluster.Observation Observed()
        => new(first.PeerId, first.InstanceId, first.PeerId, EPeerStatus.Ready, [first, second, stopped], [], 0, "Sync.TransferUnavailable",
            JsonSerializer.SerializeToElement(Array.Empty<string>()), [new(stopped.PeerId, stopped.InstanceId, "Sync.TransferUnavailable")], null);

    /// <summary>試験で起動した三台のうち C だけが停止しています。</summary>
    /// <returns>各試験段階の参加条件を満たすかどうかです。</returns>
    private bool Matches(FailoverCluster.Observation view, bool survivors = true, bool waiting = false)
        => FailoverParticipation.Matches(view, new Dictionary<string, Guid>(StringComparer.Ordinal) { ["a"] = first.InstanceId, ["b"] = second.InstanceId },
            new Dictionary<string, Guid>(StringComparer.Ordinal) { ["a"] = first.InstanceId, ["b"] = second.InstanceId, ["c"] = stopped.InstanceId }, survivors, waiting);

    /// <summary>試験内の一つの稼働実体を表します。</summary>
    /// <returns>識別子と観測状態です。</returns>
    private static PeerInfo Member(string id) => new(id, Guid.NewGuid(), "host-" + id, "127.0.0.1", 1, EPeerStatus.Ready, 1, null, DateTimeOffset.UtcNow);
}
