using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;

/// <summary>最新の保存候補と有効な共通設定が異なる場合の保守と再参加を検証します。</summary>
public sealed class OperationalSnapshotRetentionTests
{
    /// <summary>新規参加に必要な証拠だけを残し、適用後は以前の有効版の記録を回収します。</summary>
    /// <returns>履歴保守後の有効版と、切り替え後の保持件数です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainBothRevisionsUntilExplicitActivationAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Open(files.Root, json);
        PeerCluster peer = Create(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        using ClusterConfigurationStore settings = new(store, peer);
        ClusterOperationalSettings original = Settings("UTC");
        Assert.Equal(EOutcome.Succeeded, (await settings.InitializeAsync(original, true)).Outcome);
        string active = settings.Capture()!.Revision;
        ClusterOperationalSaveResult staged = await settings.SaveAsync(new(Guid.NewGuid(), Settings("Asia/Tokyo"), active, EActivationPolicy.Explicit));
        Assert.Equal(EOutcome.Succeeded, staged.Snapshot.Outcome);
        await MaintainAsync(store);

        using ClusterConfigurationStore fresh = new(store, peer);
        Assert.True(await fresh.SnapshotParticipant.HasSavedRevisionAsync(active));
        Assert.True(await fresh.SnapshotParticipant.HasSavedRevisionAsync(staged.Revision!));
        Assert.Equal(ELocalPreparationState.Prepared, (await fresh.PrepareLocalAsync()).State);
        Assert.Equal(active, fresh.Capture()!.Revision);
        Assert.Equal(EOutcome.Succeeded, (await fresh.ActivateAsync(new(Guid.NewGuid(), staged.Revision!))).Outcome);
        await MaintainAsync(store);
        Assert.Single(await store.ListAsync("snapshots"));
        Assert.False(await fresh.SnapshotParticipant.HasSavedRevisionAsync(active));
        Assert.True(await fresh.SnapshotParticipant.HasSavedRevisionAsync(staged.Revision!));
    }

    /// <summary>旧版で保存時の履歴が失われた場合も、後の有効版と照合できた場合だけ採用します。</summary>
    /// <returns>改変された記録や別の版によって適用を許可しないことの確認です。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OlderDataRequiresMatchingEffectiveSettingsAndSnapshotHashAsync(bool invalidContent, bool invalidHash)
    {
        using MediaTestFiles files = new();
        IDurableRepository store = Open(files.Root, false);
        PeerCluster peer = Create(store, files.Root);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        ClusterOperationalSettings original = Settings("UTC");
        ClusterOperationalSnapshot active = new(original, ContractJson.Hash(original), DateTimeOffset.UtcNow);
        ClusterOperationalSettings changed = Settings("Asia/Tokyo");
        ClusterOperationalSnapshot saved = new(changed, ContractJson.Hash(changed), DateTimeOffset.UtcNow);
        ClusterOperationalSnapshot captured = active;
        if (invalidContent)
        {
            captured = captured with { Settings = changed };
        }
        NodeValue value = NodeValue.FromObject(new ClusterOperationalState(saved, captured));
        string id = ClusterConfigurationStore.Id;
        SnapshotRecord snapshot = new(Guid.NewGuid().ToString("N"), id, "a", ESnapshotKind.Configuration, DateTimeOffset.UtcNow, value, ContractJson.Hash(value));
        if (invalidHash)
        {
            snapshot = snapshot with { Hash = string.Empty };
        }
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [
            new(ClusterConfigurationStore.ActivationScope, id, null, NodeValue.FromObject(active)),
            new("snapshots", snapshot.Id, null, NodeValue.FromObject(snapshot))])).Outcome);
        using ClusterConfigurationStore settings = new(store, peer);
        Assert.False(await settings.SnapshotParticipant.HasSavedRevisionAsync(active.Revision));
        LocalPreparationResult result = await settings.PrepareLocalAsync();
        if (invalidContent || invalidHash)
        {
            Assert.Equal(ELocalPreparationState.Unavailable, result.State);
            Assert.Null(settings.Capture());
            return;
        }
        Assert.Equal(ELocalPreparationState.Prepared, result.State);
        Assert.Equal(active.Revision, settings.Capture()!.Revision);
    }

    /// <summary>未圧縮期間と総保持期間を過ぎるまで保守基準を進めます。</summary>
    /// <returns>履歴整理の完了です。</returns>
    private static async Task MaintainAsync(IDurableRepository store)
    {
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (int days in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(days)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>対象の版を明確に区別できる共通設定です。</summary>
    /// <returns>指定したタイムゾーンの設定です。</returns>
    private static ClusterOperationalSettings Settings(string zone) => new(zone, EFileConflictPolicy.Fail, EFileInternalFailurePolicy.Keep,
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

    /// <summary>共有設定を保持する隔離環境です。</summary>
    /// <returns>試験用の保存先です。</returns>
    private static IDurableRepository Open(string root, bool json)
    {
        if (json)
        {
            return new JsonFileRepository(Path.Combine(root, "state.json"));
        }
        return new SqliteRepository(Path.Combine(root, "state.db"));
    }

    /// <summary>本番のネットワークを使用せずに設定を確定します。</summary>
    /// <returns>ループバックの試験用 Peer です。</returns>
    private static PeerCluster Create(IDurableRepository store, string root) => new(
        new ClusterOptions(Guid.NewGuid().ToString("N"), "a", "host", "127.0.0.1", "127.255.255.255",
            LargeSynchronizationTests.Port(), 1, true, root), store) { ReadinessCheck = _ => ValueTask.FromResult(true) };
}
