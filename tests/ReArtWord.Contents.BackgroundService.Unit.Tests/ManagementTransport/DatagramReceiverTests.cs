using System.Net;
using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ManagementTransport;

/// <summary>Windows のネットワーク設定を変更せず、実ソケットの切替と受信処理の寿命を検証します。</summary>
public sealed class DatagramReceiverTests
{
    /// <summary>同じ IP のまま分類、接続先、接続状態が変わった場合だけ待受を更新します。</summary>
    /// <returns>未分類・起動中の確定・他 NIC の変化・切断復帰に対する受信世代です。</returns>
    [Fact]
    public async Task OnlyChangesOnTheSelectedAdapterReplaceAnIdleReceiverAsync()
    {
        string selected = Guid.NewGuid().ToString();
        string unrelated = Guid.NewGuid().ToString();
        Guid network = Guid.NewGuid(), other = Guid.NewGuid();
        NetworkProfile?[] samples = [null, new(network, 0), new(network, 0), new(network, 1), new(other, 1), null, new(other, 1)];
        Dictionary<string, NetworkProfile?> adapters = new(StringComparer.Ordinal);
        List<int> changes = [];
        int index = 0;
        int reading = 0;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        ValueTask<NetworkProfile?> Observe(string id, CancellationToken _)
        {
            adapters[unrelated] = new(Guid.NewGuid(), 0);
            adapters[selected] = samples[index++];
            return ValueTask.FromResult(adapters[id]);
        }

        async Task ReadAsync(UdpClient socket, CancellationToken token)
        {
            Assert.True(socket.Client.IsBound);
            Assert.Equal(1, Interlocked.Increment(ref reading));
            changes.Add(index);
            if (index == samples.Length)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
            await WaitForCancellationAsync(token).ConfigureAwait(false);
            Interlocked.Decrement(ref reading);
        }

        using DatagramReceiver listener = new(0, IPAddress.Loopback, TimeProvider.System, Observe);
        await listener.RunAsync(selected, ReadAsync, stop.Token).ConfigureAwait(true);
        Assert.Equal([0, 2, 4, 5, 7], changes);
        Assert.Equal(0, reading);
    }

    /// <summary>分類の取得や再バインドに失敗しても受信を止めず、再試行で元の待受を解放します。</summary>
    /// <returns>再試行の前後で受信に使ったソケットの同一性と解放状態です。</returns>
    [Fact]
    public async Task FailedRebindKeepsTheOldSocketUntilRetrySucceedsAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int reads = 0, binds = 0;
        Guid network = Guid.NewGuid();
        List<Socket> sockets = [];
        ValueTask<NetworkProfile?> Observe(string _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (++reads == 1)
            {
                throw new UnauthorizedAccessException();
            }
            return ValueTask.FromResult<NetworkProfile?>(new(network, 1));
        }

        UdpClient Open(int port)
        {
            if (++binds == 2)
            {
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }
            return DatagramReceiver.Bind(port);
        }

        async Task ReadAsync(UdpClient socket, CancellationToken token)
        {
            Assert.True(socket.Client.IsBound);
            sockets.Add(socket.Client);
            if (binds == 3)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
            await WaitForCancellationAsync(token).ConfigureAwait(false);
        }

        using DatagramReceiver listener = new(0, IPAddress.Loopback, TimeProvider.System, Observe, Open);
        await listener.RunAsync(network.ToString(), ReadAsync, stop.Token).ConfigureAwait(true);
        Assert.Equal(3, reads);
        Assert.Same(sockets[0], sockets[1]);
        Assert.NotSame(sockets[1], sockets[2]);
        Assert.True(sockets[0].SafeHandle.IsClosed);
        Assert.False(sockets[2].SafeHandle.IsClosed);
    }

    /// <summary>分類の応答を待たずに停止し、停止後は新しい待受を作成しません。</summary>
    /// <returns>外部からの停止要求で観測と受信の両方が終了したことです。</returns>
    [Fact]
    public async Task StopCancelsObservationAndReceiveAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        TaskCompletionSource observing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int receives = 0;
        async ValueTask<NetworkProfile?> ObserveAsync(string _, CancellationToken token)
        {
            observing.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return null;
        }
        using DatagramReceiver listener = new(0, IPAddress.Loopback, TimeProvider.System, ObserveAsync);
        ValueTask running = new(listener.RunAsync(Guid.NewGuid().ToString(), (_, token) =>
        {
            Interlocked.Increment(ref receives);
            return WaitForCancellationAsync(token);
        }, stop.Token));
        await observing.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
        await stop.CancelAsync().ConfigureAwait(true);
        await running.ConfigureAwait(true);
        Assert.Equal(1, receives);
    }

    /// <summary>実際の受信ループと同様、取消を正常な受信終了として扱います。</summary>
    /// <returns>受信終了の確認です。</returns>
    private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }
}
