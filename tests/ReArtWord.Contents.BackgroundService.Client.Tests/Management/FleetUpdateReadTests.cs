using ReArtWord.Contents.BackgroundService.ClientHost.Updates.Fleet;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Fleet;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Client;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Management;

/// <summary>更新の受付記録と、別プロセスが発行する進捗の照会を検証します。</summary>
public sealed class FleetUpdateReadTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("fleet-progress-").FullName;
    private readonly FleetUpdateRequest request = new(Guid.NewGuid(), new(new ReleaseManifest("sample", "win-x64", "sample.exe", [], []), "payload"), []);

    /// <summary>未受付の ID だけは未登録とし、受け付けた ID の置換中に未登録へ戻しません。</summary>
    /// <returns>別の読取り元でも同じ ID を参照でき、破損は見逃さないことの確認です。</returns>
    [WindowsFact]
    public async Task LookupDistinguishesReplacementFromMissingOrInvalidInputAsync()
    {
        using FleetUpdateStore store = new(directory);
        Assert.Null(await store.ReadAsync(request.OperationId).ConfigureAwait(true));
        FleetUpdateStatus status = new(request, false, EOutcome.Unknown, [], DateTimeOffset.UtcNow);
        await store.SaveAsync(status).ConfigureAwait(true);
        string path = Path.Combine(directory, "fleet-updates", request.OperationId.ToString("N") + ".json");
        File.Move(path, path + ".tmp");
        Task<FleetUpdateStatus?> reading = store.ReadAsync(request.OperationId);
        Assert.False(reading.IsCompleted);
        File.Move(path + ".tmp", path);
        Assert.Equal(request.OperationId, (await reading.ConfigureAwait(true))!.Request.OperationId);
        await File.WriteAllTextAsync(path, "null").ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(request.OperationId)).ConfigureAwait(true);
    }

    /// <summary>ClientHost の入替中に helper の結果が一時的に見えなくなっても完了を通知しません。</summary>
    /// <returns>個別照会と履歴・通知用の表示が同じ実行中の記録を返すことの確認です。</returns>
    [WindowsFact]
    public async Task ReplacingClientProgressDoesNotCompleteTheFleetAsync()
    {
        using FleetUpdateStore store = new(directory);
        Contracts.Processes.ProcessIdentity worker = ClientUpdateFiles.Health("test").Process;
        ClientUpdateProgress client = new("Updating", false, EOutcome.Unknown, worker, DateTimeOffset.UtcNow);
        await store.SaveAsync(new(request, false, EOutcome.Unknown, [], DateTimeOffset.UtcNow, Client: client)).ConfigureAwait(true);
        ClientUpdateJob job = new(request.OperationId, request.Release.Manifest, directory + "-installed", directory,
            new Uri("http://127.0.0.1:5081/"), worker);
        ClientUpdateFiles files = new(job);
        Directory.CreateDirectory(files.Operation);
        await files.SaveAsync("Starting", false, EOutcome.Unknown).ConfigureAwait(true);
        string path = Path.Combine(files.Operation, "result.json");
        File.Move(path, path + ".tmp");
        Task<ClientUpdateProgress?> workerResult = ClientUpdateFiles.ReadAsync(directory, request.OperationId);
        Assert.False(workerResult.IsCompleted);
        Task<FleetUpdateStatus?> detail = store.ReadAsync(request.OperationId);
        Task<IReadOnlyList<FleetUpdateView>> list = store.ListViewsAsync();
        File.Move(path + ".tmp", path);
        Assert.Equal("Starting", (await workerResult.ConfigureAwait(true))!.State);
        FleetUpdateStatus running = Assert.IsType<FleetUpdateStatus>(await detail.ConfigureAwait(true));
        Assert.False(running.Completed);
        Assert.Equal("Starting", running.Client!.State);
        Assert.False(Assert.Single(await list.ConfigureAwait(true)).Completed);
        File.Delete(path);
        FleetUpdateStatus missing = Assert.IsType<FleetUpdateStatus>(await store.ReadAsync(request.OperationId).ConfigureAwait(true));
        Assert.True(missing.Completed);
        Assert.Equal(EOutcome.Unknown, missing.Outcome);
        Assert.True(Assert.Single(await store.ListViewsAsync().ConfigureAwait(true)).Completed);
        await files.SaveAsync("Restoring", false, EOutcome.Unknown).ConfigureAwait(true);
        Assert.Equal("Restoring", Assert.Single(await store.ListViewsAsync().ConfigureAwait(true)).Client!.State);
        await files.SaveAsync("RolledBack", true, EOutcome.Failed).ConfigureAwait(true);
        FleetUpdateView restored = Assert.Single(await store.ListViewsAsync().ConfigureAwait(true));
        Assert.True(restored.Completed);
        Assert.Equal(EOutcome.Failed, restored.Outcome);
    }

    /// <summary>保存中も再受付の確認と通知用の一覧から操作が消えず、保存後は最新の結果に切り替わります。</summary>
    /// <returns>同一の操作を繰り返し保存しながら照会した結果です。</returns>
    [Fact]
    public async Task ListsKeepTheAcceptedUpdateDuringPublicationAsync()
    {
        using FleetUpdateStore store = new(directory);
        FleetUpdateStatus status = new(request, false, EOutcome.Unknown, [], DateTimeOffset.UtcNow);
        await store.SaveAsync(status).ConfigureAwait(true);
        Assert.False(Assert.Single(await store.ListViewsAsync().ConfigureAwait(true)).Completed);
        for (int i = 0; i < 32; i++)
        {
            Task saving = store.SaveAsync(status with { UpdatedAt = status.UpdatedAt.AddSeconds(i) });
            Task<IReadOnlyList<FleetUpdateStatus>> history = store.ListAsync();
            Task<IReadOnlyList<FleetUpdateView>> views = store.ListViewsAsync();
            await Task.WhenAll(saving, history, views).ConfigureAwait(true);
            Assert.Equal(request.OperationId, Assert.Single(await history.ConfigureAwait(true)).Request.OperationId);
            Assert.Equal(request.OperationId, Assert.Single(await views.ConfigureAwait(true)).OperationId);
        }
        await store.SaveAsync(status with { Completed = true, Outcome = EOutcome.Succeeded }).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, Assert.Single(await store.ListViewsAsync().ConfigureAwait(true)).Outcome);
    }

    /// <summary>この試験専用の記録を削除します。</summary>
    public void Dispose() => Directory.Delete(directory, true);
}
