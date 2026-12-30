using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ReArtWord.Contents.BackgroundService.CoreService.Hosting.Composition;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>停止通知、通信終了、次のプロセスの保存先取得が逆転しないことを確認します。</summary>
public sealed class RuntimeShutdownTests
{
    /// <summary>停止に時間がかかるときも、実行中の保存を残して停止完了を通知しません。</summary>
    /// <returns>実際の Generic Host の通知順と、破棄時の再呼び出しの結果です。</returns>
    [Fact]
    public async Task HostWaitsForTheLastDrainBeforeReportingStoppedAsync()
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
        TaskCompletionSource draining = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> events = [];
        RuntimeShutdown shutdown = new(async () =>
        {
            events.Add("drain");
            draining.SetResult();
            await release.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            events.Add("offline");
        });

        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IHostedService>(shutdown);
        builder.Services.AddSingleton<IHostedService>(new RuntimeShutdown(() =>
        {
            events.Add("worker");
            return Task.CompletedTask;
        }));

        using IHost host = builder.Build();
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() => events.Add("stopped"));
        await host.StartAsync(limit.Token).ConfigureAwait(true);
        Assert.False(shutdown.Stopping);
        Task stopping = host.StopAsync(limit.Token);
        try
        {
            await TestCheckpoint.WaitAsync(draining.Task, stopping, "終了処理の開始", limit.Token).ConfigureAwait(true);
            Assert.True(shutdown.Stopping);
            Assert.False(lifetime.ApplicationStopped.IsCancellationRequested);
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await stopping.ConfigureAwait(true);
        }
        await shutdown.StopAsync(limit.Token).ConfigureAwait(true);
        Assert.Equal(["worker", "drain", "offline", "stopped"], events);
    }

    /// <summary>旧版 Core の共有使用中は待ち、保存先の解放後に専有します。待機の取消は所有者に影響しません。</summary>
    /// <returns>同じファイルを使う旧版、現行版、停止中保守の相互排他です。</returns>
    [Fact]
    public async Task CoreWaitsForPreviousVersionsAndExcludesOfflineMaintenanceAsync()
    {
        using MediaTestFiles files = new();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
        ValueTask<FileStream?> successor;
        using (FileStream legacy = HistoryRuntimeLease.Acquire(files.Root))
        {
            successor = new(HistoryRuntimeLease.TryAcquireCoreAsync(files.Root, limit.Token));
            Assert.False(successor.IsCompleted);
        }
        using FileStream? current = await successor.ConfigureAwait(true);
        Assert.ThrowsAny<IOException>(() =>
        {
            using FileStream unexpected = HistoryRuntimeLease.AcquireOffline(files.Root);
        });

        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        ValueTask<FileStream?> another = new(HistoryRuntimeLease.TryAcquireCoreAsync(files.Root, cancel.Token));
        Assert.False(another.IsCompleted);
        await cancel.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using FileStream? unexpected = await another.ConfigureAwait(true);
        }).ConfigureAwait(true);
        Assert.NotNull(current);
        Assert.True(current.CanRead);
    }
}
