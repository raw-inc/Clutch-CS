using System.Net;
using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.AI;

/// <summary>API の応答準備と試験終了の順序を、実際のループバック接続で確認します。</summary>
public sealed class AiWireFixtureTests
{
    /// <summary>受信済みの要求でも、待受の終了後はヘッダーを設定できません。</summary>
    /// <returns>応答の準備を始めずに停止を検出した結果です。</returns>
    [Fact]
    public async Task StoppedListenerRejectsLateHeadersAsync()
    {
        using LoopbackHttpListener listener = new();
        using TcpClient client = new();
        using CancellationTokenSource guard = new(BlockingCheckpoint.Guard);
        await SendAsync(client, listener.BaseUri, guard.Token);
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(guard.Token);
        listener.Dispose();
        Assert.False(listener.TryPrepare(context.Response, 500, "application/json", 2));
    }

    /// <summary>受付後に停止した場合も、応答の処理を回収し、処理自体の不具合は報告します。</summary>
    /// <returns>応答待ちの終了と、終了中のエラーを区別できることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownWaitsForTheCallbackAndPreservesItsFailureAsync(bool fail)
    {
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AiWireResponse> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AiWireFixture server = new((_, _) =>
        {
            received.TrySetResult();
            return release.Task;
        });

        using TcpClient client = new();
        using CancellationTokenSource guard = new(BlockingCheckpoint.Guard);
        bool entered = false;
        bool waited;
        try
        {
            await SendAsync(client, server.BaseUri, guard.Token);
            await received.Task.WaitAsync(guard.Token);
            entered = true;
        }
        finally
        {
            Task stopping = server.DisposeAsync().AsTask();
            waited = !stopping.IsCompleted;
            if (entered && fail)
            {
                InvalidOperationException failure = new("fixture callback");
                release.SetException(failure);
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => stopping.WaitAsync(guard.Token)));
            }
            else
            {
                release.TrySetResult(AiWireResponse.Json("{}", 500));
                await stopping.WaitAsync(guard.Token);
            }
        }
        Assert.True(waited);
        Assert.Single(server.Requests);
    }

    /// <summary>停止時の通信エラーと試験の判定を切り離すため、応答を読まずに接続を維持します。</summary>
    /// <returns>試験用サーバーへの要求の送信です。</returns>
    private static async Task SendAsync(TcpClient client, Uri endpoint, CancellationToken cancellationToken)
    {
        await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, cancellationToken).ConfigureAwait(false);
        string request = $"GET / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nConnection: close\r\n\r\n";
        await client.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);
    }
}
