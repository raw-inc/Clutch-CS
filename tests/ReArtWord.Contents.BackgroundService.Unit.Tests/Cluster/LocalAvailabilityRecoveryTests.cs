using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>通信や保存先が復旧した後も、現在の参加条件と同期の成否を区別します。</summary>
public sealed class LocalAvailabilityRecoveryTests
{
    /// <summary>復旧した参加待ちの Peer は判断照会に応じられますが、通常処理には参加しません。</summary>
    /// <returns>障害の継続、新たな障害との競合、復旧後の通知です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyCurrentLocalCheckCanResumeSynchronizationAsync(bool detached)
    {
        using MediaTestFiles files = new();
        ClusterOptions options = new("test", "a", "host", "127.0.0.1", "127.255.255.255", 12345, 1, false, files.Root);
        PeerMembership membership = new(options, Guid.NewGuid(), TimeProvider.System);
        SqliteRepository store = new(Path.Combine(files.Root, "state.db"));
        using PeerRecovery recovery = new(options, store, membership) { ReadinessCheck = _ => ValueTask.FromResult(false) };
        await recovery.InitializeAsync();
        if (detached)
        {
            await recovery.DetachAsync();
        }
        await recovery.CheckAvailabilityAsync();
        membership.SetLocal(EPeerStatus.Syncing, backgroundSync: true);
        Assert.Equal(EPeerStatus.Unavailable, membership.CreateAnnouncement("digest").Peer.Status);

        // 通知の見かけは同じ Unavailable でも、検査中に起きた別の障害はまだ回復確認が済んでいません。
        recovery.ReadinessCheck = _ =>
        {
            membership.SetLocal(EPeerStatus.Unavailable);
            return ValueTask.FromResult(true);
        };

        await recovery.CheckAvailabilityAsync();
        Assert.Equal(EPeerStatus.Unavailable, membership.CreateAnnouncement("digest").Peer.Status);
        recovery.ReadinessCheck = _ => ValueTask.FromResult(true);
        await recovery.CheckAvailabilityAsync();
        await recovery.RecoverAloneAsync();
        Assert.Equal(detached ? EPeerStatus.Detached
                              : EPeerStatus.Syncing, membership.CreateAnnouncement("digest").Peer.Status);
        Assert.Null(membership.Coordinator);
        Assert.Null(Assert.Single(membership.Snapshot()).ReadySince);
        Assert.Equal(detached ? "detached"
                              : null, (await store.ReadAsync("cluster:test", "a"))?.Value?.GetString());
    }

    /// <summary>参加の確定中に起きた保存障害を、先に完了した参加条件の確認で上書きしません。</summary>
    /// <returns>通常参加が拒否され、再起動後に単独復旧が許可されないことの確認です。</returns>
    [Fact]
    public async Task FailureDuringMarkerWriteDoesNotGrantStandaloneRecoveryAsync()
    {
        using MediaTestFiles files = new();
        ClusterOptions options = new("test", "a", "host", "127.0.0.1", "127.255.255.255", 12345, 1, false, files.Root);
        PeerMembership membership = new(options, Guid.NewGuid(), TimeProvider.System);
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        using PeerRecovery recovery = new(options, store, membership) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await recovery.InitializeAsync();
        const string marker = "cluster:test";
        store.Applying = (scope, _) =>
        {
            if (string.Equals(scope, marker, StringComparison.Ordinal))
            {
                membership.SetLocal(EPeerStatus.Unavailable);
            }
        };

        await recovery.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Unavailable, Assert.Single(membership.Snapshot()).Status);
        store.Applying = null;
        PeerMembership after = new(options, Guid.NewGuid(), TimeProvider.System);
        using PeerRecovery restarted = new(options, store, after) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        await restarted.InitializeAsync();
        await restarted.RecoverAloneAsync();
        Assert.Equal(EPeerStatus.Syncing, Assert.Single(after.Snapshot()).Status);
    }
}
