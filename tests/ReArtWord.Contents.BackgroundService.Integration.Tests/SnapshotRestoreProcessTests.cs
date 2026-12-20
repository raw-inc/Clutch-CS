using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>別の CoreService が保持している設定を、管理 API から復元します。</summary>
public sealed class SnapshotRestoreProcessTests
{
    /// <summary>復元後の編集を許可し、以前の復元結果を照会しても、その編集が元に戻らないことを確認します。</summary>
    /// <returns>2 台の保存版、編集保護、後続の復元結果の確認です。</returns>
    [Fact]
    public async Task RecoveringACompletedRemoteRestorePreservesLaterEditsAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true), second = new(cluster, "b", port, false);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        foreach (CorePeer peer in new[] { first, second })
        {
            await CorePeer.WaitAsync(async token =>
            {
                JsonElement status = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(true);
                return status.GetProperty("peers").EnumerateArray().Count(item => string.Equals(item.GetProperty("status").GetString(), "ready", StringComparison.Ordinal)) == 2;
            }).ConfigureAwait(true);
        }

        WorkflowDefinition definition = new("screen", "Original", [new("pass", "control.pass", JsonSerializer.SerializeToElement(new { }))], [], Enabled: true);
        WorkflowSaveResult original = await SaveAsync(first, definition, null).ConfigureAwait(true);
        await WaitForActivationAsync(second, definition.Id, original.Revision).ConfigureAwait(true);
        SnapshotTarget target = new(definition.Id, "b", ESnapshotKind.Configuration);
        SnapshotCaptureResult source = await first.PostAsync<SnapshotCaptureResult>("snapshots.capture", new SnapshotCaptureRequest(Guid.NewGuid(), target)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, source.Result.Outcome);
        WorkflowSaveResult edited = await SaveAsync(first, definition with { Name = "Edited" }, original.Revision).ConfigureAwait(true);
        await WaitForActivationAsync(second, definition.Id, edited.Revision).ConfigureAwait(true);
        SnapshotRestoreRequest request = new(Guid.NewGuid(), [new(target, source.Snapshot!.Id)]);
        SnapshotRestoreResult restored = await first.PostAsync<SnapshotRestoreResult>("snapshots.restore", request).ConfigureAwait(true);
        Assert.True(restored.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(restored, ContractJson.Options));

        foreach (CorePeer peer in new[] { first, second })
        {
            Assert.Empty(await peer.GetAsync<SnapshotEditLock[]>("snapshots.locks").ConfigureAwait(true));
            Assert.Equal(original.Revision, await RevisionAsync(peer, definition.Id).ConfigureAwait(true));
        }
        WorkflowSaveResult later = await SaveAsync(second, definition with { Name = "Later" }, original.Revision).ConfigureAwait(true);
        SnapshotRestoreResult known = await first.PostAsync<SnapshotRestoreResult>("snapshots.recover", request).ConfigureAwait(true);
        Assert.Equal(ContractJson.Hash(restored), ContractJson.Hash(known));
        Assert.Equal(later.Revision, await RevisionAsync(first, definition.Id).ConfigureAwait(true));
        SnapshotRestoreResult next = await first.PostAsync<SnapshotRestoreResult>("snapshots.restore", request with { OperationId = Guid.NewGuid() }).ConfigureAwait(true);
        Assert.True(next.Outcome == EOutcome.Succeeded, JsonSerializer.Serialize(next, ContractJson.Options));
        Assert.Equal(original.Revision, await RevisionAsync(second, definition.Id).ConfigureAwait(true));
    }

    /// <summary>保存が他の Peer にも反映されたことを確認してから次の操作に進みます。</summary>
    /// <returns>次の編集の基準になる保存結果です。</returns>
    private static async Task<WorkflowSaveResult> SaveAsync(CorePeer peer, WorkflowDefinition definition, string? revision)
    {
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, revision)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Saved.Outcome);
        Assert.Equal(EOutcome.Succeeded, saved.Shared.Outcome);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        Assert.NotNull(saved.Revision);
        return saved;
    }

    /// <summary>設定の共有と反映は別の段階なので、復元先の有効版を確認してから取得・復元します。</summary>
    /// <returns>指定した版が実際に反映されるまでの待機です。</returns>
    private static Task WaitForActivationAsync(CorePeer peer, string id, string? revision)
        => CorePeer.WaitAsync(async token =>
        {
            JsonElement state = await peer.GetAsync<JsonElement>("workflows.read", id, token).ConfigureAwait(true);
            return string.Equals(state.GetProperty("effectiveRevision").GetString(), revision, StringComparison.Ordinal);
        });

    /// <summary>復元操作の応答とは別に、実際に保存された版を照会します。</summary>
    /// <returns>指定した Peer の保存版です。</returns>
    private static async Task<string?> RevisionAsync(CorePeer peer, string id)
    {
        JsonElement state = await peer.GetAsync<JsonElement>("workflows.read", id).ConfigureAwait(true);
        return state.GetProperty("saved").GetProperty("revision").GetString();
    }
}
