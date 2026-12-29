using System.Net;
using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Communication;

/// <summary>待受失敗の通知中に停止しても、ポートを解放して取消結果を返すことを確認します。</summary>
[Collection(nameof(MultiPortListenerTests))]
public sealed class ListenerCancellationTests
{
    /// <summary>実ポートの競合を起こし、利用不能の通知を処理している間に取り消します。</summary>
    /// <returns>通知からの取消例外を漏らさず、先に確保したポートも残さない確認です。</returns>
    [Theory]
    [InlineData("tcp.listen", true)]
    [InlineData("osc.tcp.listen", true)]
    [InlineData("udp.receive", false)]
    [InlineData("osc.udp.receive", false)]
    [InlineData("artnet.receive", false)]
    [InlineData("http.listen", true)]
    [InlineData("websocket.listen", true)]
    public async Task CancellationDuringUnavailableNotificationReturnsCancelled(string type, bool tcp)
    {
        int[] ports = MultiPortListenerTests.AvailablePair(tcp);
        SocketType socketType = SocketType.Dgram;
        ProtocolType protocol = ProtocolType.Udp;
        if (tcp)
        {
            socketType = SocketType.Stream;
            protocol = ProtocolType.Tcp;
        }
        using Socket occupied = new(AddressFamily.InterNetwork, socketType, protocol);
        occupied.Bind(new IPEndPoint(IPAddress.Loopback, ports[1]));
        if (tcp)
        {
            occupied.Listen();
        }
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource reporting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { localPort = ports }));
        NodeSourceContext context = new(initial, () => initial, (_, _) => ValueTask.CompletedTask, () => false, async (status, token) =>
        {
            if (status.State == ESourceState.Unavailable)
            {
                reporting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
        });

        Task<NodeResult> running = ((ISourceNode)SocketNodeTests.Find(type)).RunAsync(context, cancellation.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runningLifetime = new TestTaskLifetime(running, cancellation).ConfigureAwait(true);
        try
        {
            await reporting.Task.WaitAsync(cancellation.Token).ConfigureAwait(true);
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(true);
        }
        Assert.Equal(EOutcome.Cancelled, (await running.ConfigureAwait(true)).Outcome);
        using Socket released = new(AddressFamily.InterNetwork, socketType, protocol);
        released.Bind(new IPEndPoint(IPAddress.Loopback, ports[0]));
    }

    /// <summary>通知側が呼び出し元の取消を先に受け取っても、待受から例外が漏れないことを確認します。</summary>
    /// <returns>連動トークンへ取消が届く前に通知を打ち切った結果です。</returns>
    [Theory]
    [InlineData("tcp.listen", true)]
    [InlineData("osc.tcp.listen", true)]
    [InlineData("udp.receive", false)]
    [InlineData("osc.udp.receive", false)]
    [InlineData("artnet.receive", false)]
    public async Task CallerCancellationBeforePropagationReturnsCancelledAsync(string type, bool tcp)
    {
        using Socket occupied = MultiPortListenerTests.Socket(tcp);
        NodeExecutionContext initial = Occupy(occupied);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource reporting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource interrupt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeSourceContext context = new(initial, () => initial, (_, _) => ValueTask.CompletedTask, () => false, async (status, _) =>
        {
            if (status.State == ESourceState.Unavailable)
            {
                reporting.TrySetResult();
                await interrupt.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                cancellation.Token.ThrowIfCancellationRequested();
            }
        });

        Task<NodeResult> running = ((ISourceNode)SocketNodeTests.Find(type)).RunAsync(context, cancellation.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = new TestTaskLifetime(running, cancellation).ConfigureAwait(true);
        await reporting.Task.WaitAsync(timeout.Token).ConfigureAwait(true);

        // 後から登録したコールバックを先に実行し、通知処理の終了まで連動先への伝播を保留します。
        // 10 秒は試験の中断用で、実行順はタイマーではなく二つの合図で決めます。
        using ManualResetEventSlim resume = new();
        using CancellationTokenRegistration barrier = cancellation.Token.Register(() =>
        {
            interrupt.TrySetResult();
            resume.Wait(timeout.Token);
        });

        Task cancelling = cancellation.CancelAsync();
        try
        {
            NodeResult result = await running.WaitAsync(timeout.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Cancelled, result.Outcome);
        }
        finally
        {
            resume.Set();
            await cancelling.ConfigureAwait(true);
        }
    }

    /// <summary>ポート競合の通知待ちも、予定停止で打ち切ります。</summary>
    /// <returns>緊急取消を使わず正常終了できることの確認です。</returns>
    [Theory]
    [InlineData("tcp.listen", true)]
    [InlineData("osc.tcp.listen", true)]
    [InlineData("udp.receive", false)]
    [InlineData("osc.udp.receive", false)]
    [InlineData("artnet.receive", false)]
    [InlineData("http.listen", true)]
    [InlineData("websocket.listen", true)]
    public async Task StopDuringUnavailableNotificationSucceedsAsync(string type, bool tcp)
    {
        using Socket occupied = MultiPortListenerTests.Socket(tcp);
        NodeExecutionContext initial = Occupy(occupied);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource stop = new();
        TaskCompletionSource<CancellationToken> reporting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeSourceContext context = new(initial, () => initial, (_, _) => ValueTask.CompletedTask, () => false, async (status, token) =>
        {
            if (status.State == ESourceState.Unavailable)
            {
                reporting.TrySetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
        }, stop.Token);

        Task<NodeResult> running = ((ISourceNode)SocketNodeTests.Find(type)).RunAsync(context, timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable cleanup = new TestTaskLifetime(running, timeout).ConfigureAwait(true);
        CancellationToken notification = await reporting.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
        await stop.CancelAsync().ConfigureAwait(true);
        Assert.True(notification.IsCancellationRequested);
        Assert.Equal(EOutcome.Succeeded, (await running.WaitAsync(timeout.Token).ConfigureAwait(true)).Outcome);
    }

    /// <summary>OS が割り当てたポートを占有し、待受を開始できない状態にします。</summary>
    /// <returns>占有中のポートを指定した実行設定です。</returns>
    private static NodeExecutionContext Occupy(Socket socket)
    {
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        if (socket.SocketType == SocketType.Stream)
        {
            socket.Listen();
        }
        return SocketNodeTests.Context(SocketNodeTests.Settings(new { localPort = ((IPEndPoint)socket.LocalEndPoint!).Port }));
    }
}
