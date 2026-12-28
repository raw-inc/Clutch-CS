using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実際の Core が保存先の専有を維持し、再起動で同じ Peer が再参加できることを確認します。</summary>
public sealed class CoreLifetimeProcessTests
{
    /// <summary>稼働中は同じ保存先を取得できず、終了後の起動では別の実体として合流します。</summary>
    /// <returns>保存先を解放する前後の取得結果と、同名競合のない再参加です。</returns>
    [Fact]
    public async Task SuccessorWaitsForTheRunningCoreAndRejoinsAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true);
        CorePeer second = new(cluster, "b", port, false);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        JsonElement original = await first.StartAsync().ConfigureAwait(true);
        await second.StartAsync().ConfigureAwait(true);
        await WaitForPeerAsync(second, original.GetProperty("instanceId").GetGuid()).ConfigureAwait(true);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        string storage = Path.Combine(first.DirectoryPath, "state");

        // 旧版同士では共有できたファイルも排他されるため、旧版への切り戻しでも二重に起動しません。
        Assert.ThrowsAny<IOException>(() =>
        {
            using FileStream legacy = HistoryRuntimeLease.Acquire(storage);
        });

        ValueTask<FileStream?> waiting = new(HistoryRuntimeLease.TryAcquireCoreAsync(storage, deadline.Token));
        Assert.False(waiting.IsCompleted);
        await first.StopAsync(deadline.Token).ConfigureAwait(true);
        using (FileStream? next = await waiting.ConfigureAwait(true))
        {
            Assert.NotNull(next);
            Assert.True(next.CanWrite);
        }
        JsonElement restarted = await first.StartAsync().ConfigureAwait(true);
        Guid current = restarted.GetProperty("instanceId").GetGuid();
        Assert.NotEqual(original.GetProperty("instanceId").GetGuid(), current);
        await WaitForPeerAsync(second, current).ConfigureAwait(true);
    }

    /// <summary>再起動前の発見記録でなく、今回起動した実体が Ready になるまで待ちます。</summary>
    /// <returns>相手の管理 API で確認した参加結果です。</returns>
    private static Task WaitForPeerAsync(CorePeer observer, Guid instance, CancellationToken cancellationToken = default)
        => CorePeer.WaitAsync(async token => (await observer.GetAsync<JsonElement>("status", token).ConfigureAwait(false)).GetProperty("peers").EnumerateArray()
            .Any(peer => peer.GetProperty("instanceId").GetGuid() == instance && peer.GetProperty("status").GetString() is "ready"), cancellationToken);
}
