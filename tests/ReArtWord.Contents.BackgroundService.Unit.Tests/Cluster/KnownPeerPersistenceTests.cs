using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>既知 Peer の書き込み中に次の参加通知を受けた場合の参加判定と、再起動後の復元を確認します。</summary>
public sealed class KnownPeerPersistenceTests
{
    /// <summary>保存対象を取り出した後に参加した Peer も、次の生存通知を待たずに保存します。</summary>
    /// <returns>合流した実体と明示離脱の復元結果です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterAnnouncementIsPersistedWithoutLosingReadinessAsync(bool heartbeat)
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root);
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        PeerMembership membership = Membership(options);
        using PeerRecovery recovery = Recovery(options, store, membership);
        await recovery.InitializeAsync();
        PeerInfo before = Assert.Single(membership.Snapshot());
        Assert.Equal(EPeerStatus.Ready, before.Status);
        Observe(membership, "b");
        int writes = 0;
        store.WritingSnapshot = () =>
        {
            if (++writes == 1)
            {
                Observe(membership, "c", EPeerStatus.Detached);
            }
        };

        if (heartbeat)
        {
            await recovery.CheckAvailabilityAsync();
        }
        else
        {
            Assert.True(await recovery.PersistKnownAsync());
        }
        Assert.Equal(before, Local(membership));
        Assert.True(await recovery.PersistKnownAsync());
        Assert.Equal(2, writes);

        PeerMembership restarted = Membership(options);
        using PeerRecovery restored = Recovery(options with { NewCluster = false }, store, restarted);
        await restored.InitializeAsync();
        Assert.Equal(EPeerStatus.Unavailable, restarted.Snapshot().Single(peer => string.Equals(peer.PeerId, "b", StringComparison.Ordinal)).Status);
        Assert.Equal(EPeerStatus.Detached, restarted.Snapshot().Single(peer => string.Equals(peer.PeerId, "c", StringComparison.Ordinal)).Status);
    }

    /// <summary>変更が続いても一度の処理で全通知を追いかけず、未保存のまま新たな参加を確定しません。</summary>
    /// <returns>次の定期確認で追いつけることと、既存の参加状態の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuousChangesDeferAdmissionWithoutReportingStorageFailureAsync(bool alreadyReady)
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root) with { NewCluster = alreadyReady };
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        PeerMembership membership = Membership(options);
        using PeerRecovery recovery = Recovery(options, store, membership);
        await recovery.InitializeAsync();
        PeerInfo before = Local(membership);
        Observe(membership, "b");
        int writes = 0;
        store.WritingSnapshot = () =>
        {
            Assert.InRange(++writes, 1, 2);
            Observe(membership, "new-" + writes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        };

        if (alreadyReady)
        {
            await recovery.CheckAvailabilityAsync();
        }
        else
        {
            await recovery.BecomeReadyAsync();
            Assert.Null(await store.ReadAsync("cluster:test", "a"));
        }
        Assert.Equal(2, writes);
        Assert.Equal(before, Local(membership));
        store.WritingSnapshot = null;
        await recovery.CheckAvailabilityAsync();
        Assert.Equal(3, (await store.ReadAsync("peer:a:membership", "known"))!.Value!.Json.GetProperty("Peers").GetArrayLength());
        await recovery.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Ready, Local(membership).Status);
    }

    /// <summary>追従時の実際の失敗は参加を止め、取消時は未保存の世代を次回に残します。</summary>
    /// <returns>成功済みの版と再保存された版の内容です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedFollowUpDoesNotAdvanceTheSavedRevisionAsync(bool cancel)
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root);
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        PeerMembership membership = Membership(options);
        using PeerRecovery recovery = Recovery(options, store, membership);
        await recovery.InitializeAsync();
        Observe(membership, "b");
        using CancellationTokenSource stop = new();
        int writes = 0;
        store.WritingSnapshot = () =>
        {
            if (++writes == 1)
            {
                Observe(membership, "c");
            }
            else if (cancel)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            else
            {
                store.FailScope = "peer:a:membership";
            }
        };

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.PersistKnownAsync(stop.Token).AsTask());
            Assert.Equal(EPeerStatus.Ready, Local(membership).Status);
        }
        else
        {
            Assert.False(await recovery.PersistKnownAsync());
            Assert.Equal(EPeerStatus.Unavailable, Local(membership).Status);
        }
        Assert.Equal(1, (await store.ReadAsync("peer:a:membership", "known"))!.Value!.Json.GetProperty("Peers").GetArrayLength());
        store.WritingSnapshot = null;
        store.FailScope = null;
        Assert.True(await recovery.PersistKnownAsync());
        Assert.Equal(2, (await store.ReadAsync("peer:a:membership", "known"))!.Value!.Json.GetProperty("Peers").GetArrayLength());
    }

    /// <summary>保存中に退役した Peer を、古いスナップショットから復活させません。</summary>
    /// <returns>次の起動で退役した相手を既知集合に含めないことの確認です。</returns>
    [Fact]
    public async Task RetirementDuringSaveRemovesThePeerFromTheRetainedSetAsync()
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root);
        SqliteRepository store = new(Path.Combine(files.Root, "state.db"));
        PeerMembership membership = Membership(options);
        FailingRepository fixture = new(store);
        using PeerRecovery recovery = Recovery(options, fixture, membership);
        await recovery.InitializeAsync();
        Observe(membership, "b");
        fixture.WritingSnapshot = () => membership.Retire("b");
        Assert.True(await recovery.PersistKnownAsync());
        Assert.Equal(EPeerStatus.Ready, Local(membership).Status);
        PeerMembership restarted = Membership(options);
        using PeerKnownMembers known = new(options, store, restarted);
        await known.InitializeAsync(true);
        Assert.Single(restarted.Snapshot());
    }

    /// <summary>ローカルの参加条件を確認している間の変更も、通常参加を許可する前に保存します。</summary>
    /// <returns>新しい通知を保存するまで復旧マーカーを書き込まないことの確認です。</returns>
    [Fact]
    public async Task AnnouncementDuringReadinessCheckDefersTheFirstAdmissionAsync()
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root) with { NewCluster = false };
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        PeerMembership membership = Membership(options);
        using PeerRecovery recovery = Recovery(options, store, membership);
        await recovery.InitializeAsync();
        recovery.ReadinessCheck = _ =>
        {
            Observe(membership, "b");
            return ValueTask.FromResult(true);
        };

        await recovery.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Syncing, Local(membership).Status);
        Assert.Null(await store.ReadAsync("cluster:test", "a"));
        recovery.ReadinessCheck = _ => ValueTask.FromResult(true);
        await recovery.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Ready, Local(membership).Status);
        Assert.Equal(1, (await store.ReadAsync("peer:a:membership", "known"))!.Value!.Json.GetProperty("Peers").GetArrayLength());
    }

    /// <summary>参加を記録する間に別の Peer が加わった場合も、保存前の集合で単独復旧を許可しません。</summary>
    /// <returns>再起動しても単独では参加せず、最新の集合を保存した後で参加できることの確認です。</returns>
    [Fact]
    public async Task AnnouncementDuringMarkerWriteDefersAdmissionUntilSavedAsync()
    {
        using MediaTestFiles files = new();
        ClusterOptions options = Options(files.Root) with { NewCluster = false };
        FailingRepository store = new(new SqliteRepository(Path.Combine(files.Root, "state.db")));
        PeerMembership membership = Membership(options);
        using PeerRecovery recovery = Recovery(options, store, membership);
        await recovery.InitializeAsync();
        const string marker = "cluster:test";
        store.Applying = (scope, _) =>
        {
            if (string.Equals(scope, marker, StringComparison.Ordinal))
            {
                store.Applying = null;
                Observe(membership, "b");
            }
        };

        await recovery.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Syncing, Local(membership).Status);
        Assert.True(await recovery.PersistKnownAsync());
        PeerMembership after = Membership(options);
        using PeerRecovery restarted = Recovery(options, store, after);
        await restarted.InitializeAsync();
        await restarted.RecoverAloneAsync();
        Assert.Equal(EPeerStatus.Syncing, Local(after).Status);
        Assert.Equal(2, after.Snapshot().Count);
        await restarted.BecomeReadyAsync();
        Assert.Equal(EPeerStatus.Ready, Local(after).Status);
    }

    /// <summary>別の試験や実ネットワークに接続しない参加設定を作ります。</summary>
    /// <returns>初回参加を許可したローカル設定です。</returns>
    private static ClusterOptions Options(string root) => new("test", "a", "host-a", "127.0.0.1", "127.255.255.255", 12345, 1, true, root);

    /// <summary>再起動のたびに別の実体として参加させます。</summary>
    /// <returns>保存前の参加情報です。</returns>
    private static PeerMembership Membership(ClusterOptions options) => new(options, Guid.NewGuid(), TimeProvider.System);

    /// <summary>既知集合の保存以外の参加条件は正常にします。</summary>
    /// <returns>試験用の復旧処理です。</returns>
    private static PeerRecovery Recovery(ClusterOptions options, FailingRepository store, PeerMembership membership)
        => new(options, store, membership) { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>合流した相手と区別して、自分の参加状態を取得します。</summary>
    /// <returns>現在のローカル実体です。</returns>
    private static PeerInfo Local(PeerMembership membership) => membership.Snapshot().Single(peer => peer.InstanceId == membership.InstanceId);

    /// <summary>通信間隔に依存せず、書き込み中に別の実体から新しい通知を受けた順序を作ります。</summary>
    private static void Observe(PeerMembership membership, string id, EPeerStatus status = EPeerStatus.Ready)
    {
        PeerInfo peer = Local(membership) with { PeerId = id, HostId = "host-" + id, InstanceId = Guid.NewGuid(), Status = status };
        Assert.True(membership.Observe(new(peer, "digest", null, null, 1), peer.Address));
    }
}
