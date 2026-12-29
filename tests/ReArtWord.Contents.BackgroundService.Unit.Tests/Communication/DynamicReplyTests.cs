using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Nodes.Communication;
using ReArtWord.Contents.BackgroundService.Nodes.Communication.Replies;
using ReArtWord.Contents.BackgroundService.Nodes.Communication.Tcp;
using ReArtWord.Contents.BackgroundService.Runtime.Networking;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Communication;

/// <summary>ワークフロー応答の所有Peer、drain、期限と送信後不明を検証します。</summary>
public sealed class DynamicReplyTests
{
    /// <summary>返信開始前のHTTP切断はハンドルを失効させ、後着送信を拒否します。</summary>
    /// <returns>試験が終了するまでの非同期処理。</returns>
    [Fact]
    public async Task DisconnectedHttpRequestRejectsLateReplyAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using CancellationTokenSource abortClient = new();
        IReadOnlyList<INode> nodes = CommunicationNodeRegistration.Create(new TestSecretStore());
        Channel<NodeEmission> emissions = Channel.CreateUnbounded<NodeEmission>();
        TaskCompletionSource<string> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { replyMode = "workflow", count = 1 }));
        Task<NodeResult> run = Source(nodes, "http.listen").RunAsync(Context(initial, emissions, listening), timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runLifetime = new TestTaskLifetime(run, timeout).ConfigureAwait(true);
        string url = await listening.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
        using HttpClient client = new();
        Task<HttpResponseMessage> request = client.GetAsync(new Uri(url), abortClient.Token);
        NodeEmission input = await emissions.Reader.ReadAsync(timeout.Token).ConfigureAwait(true);
        await abortClient.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await run.WaitAsync(timeout.Token).ConfigureAwait(true)).Outcome);
        NodeExecutionContext reply = ReplyContext(input.Result.Outputs["request"], NodeValue.FromObject("late"));
        Assert.Equal(EOutcome.NotExecuted, (await Action(nodes, "http.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
    }

    /// <summary>通常停止後も受付済みHTTPへ生成した応答を返します。</summary>
    /// <returns>試験が終了するまでの非同期処理。</returns>
    [Fact]
    public async Task HttpWorkflowReplyDrainsAndRejectsWrongOwnerAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using CancellationTokenSource stop = new();
        CommunicationReplyRegistry registry = new();
        IReadOnlyList<INode> nodes = CommunicationNodeRegistration.Create(new TestSecretStore(), registry);
        Channel<NodeEmission> emissions = Channel.CreateUnbounded<NodeEmission>();
        TaskCompletionSource<string> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { replyMode = "workflow", count = 1 }));
        NodeSourceContext source = Context(initial, emissions, listening, stop.Token);
        Task<NodeResult> run = Source(nodes, "http.listen").RunAsync(source, timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runLifetime = new TestTaskLifetime(run, timeout).ConfigureAwait(true);
        string url = await listening.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
        using HttpClient client = new();
        Task<HttpResponseMessage> responseTask = client.GetAsync(new Uri(url), timeout.Token);
        NodeEmission input = await emissions.Reader.ReadAsync(timeout.Token).ConfigureAwait(true);
        NodeExecutionContext reply = ReplyContext(input.Result.Outputs["request"], NodeValue.FromObject(new { statusCode = 202, body = new { answer = "generated" } }));
        Assert.Equal(EOutcome.NotExecuted, (await Action(nodes, "http.reply").ExecuteAsync(reply with { PeerId = "other-peer" }, timeout.Token).ConfigureAwait(true)).Outcome);
        await stop.CancelAsync().ConfigureAwait(true);
        Assert.False(run.IsCompleted);
        Assert.Equal(EOutcome.Succeeded, (await Action(nodes, "http.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
        using HttpResponseMessage response = await responseTask.ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("{\"answer\":\"generated\"}", await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await run.ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, input.Result.Outcome);
        Assert.False(emissions.Reader.TryRead(out _));
        Assert.Equal(0, registry.PendingCount);
        Assert.Equal(EOutcome.NotExecuted, (await Action(nodes, "http.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
    }

    /// <summary>無返信期限切れは504を返し、後着返信を送信しません。</summary>
    /// <returns>試験が終了するまでの非同期処理。</returns>
    [Fact]
    public async Task ExpiredHttpHandleDoesNotRewriteSuccessfulInputAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        CommunicationReplyRegistry registry = new();
        IReadOnlyList<INode> nodes = CommunicationNodeRegistration.Create(new TestSecretStore(), registry);
        Channel<NodeEmission> emissions = Channel.CreateUnbounded<NodeEmission>();
        TaskCompletionSource<string> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { replyMode = "workflow", count = 1, timeoutMs = 150 }));
        Task<NodeResult> run = Source(nodes, "http.listen").RunAsync(Context(initial, emissions, listening), timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runLifetime = new TestTaskLifetime(run, timeout).ConfigureAwait(true);
        string url = await listening.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
        using HttpClient client = new();
        Task<HttpResponseMessage> responseTask = client.GetAsync(new Uri(url), timeout.Token);
        NodeEmission input = await emissions.Reader.ReadAsync(timeout.Token).ConfigureAwait(true);
        using HttpResponseMessage response = await responseTask.ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        NodeExecutionContext reply = ReplyContext(input.Result.Outputs["request"], NodeValue.FromObject("late"));
        Assert.Equal(EOutcome.NotExecuted, (await Action(nodes, "http.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, input.Result.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await run.ConfigureAwait(true)).Outcome);
        Assert.Equal(0, registry.PendingCount);
    }

    /// <summary>取得したフレームの結果から後続TCP replyを生成します。</summary>
    /// <returns>試験が終了するまでの非同期処理。</returns>
    [Fact]
    public async Task TcpWorkflowReplyUsesOriginalFramingExactlyOnceAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        CommunicationReplyRegistry registry = new();
        IReadOnlyList<INode> nodes = CommunicationNodeRegistration.Create(new TestSecretStore(), registry);
        Channel<NodeEmission> emissions = Channel.CreateUnbounded<NodeEmission>();
        TaskCompletionSource<string> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { replyMode = "workflow", framing = "line", count = 1 }));
        Task<NodeResult> run = Source(nodes, "tcp.listen").RunAsync(Context(initial, emissions, listening), timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runLifetime = new TestTaskLifetime(run, timeout).ConfigureAwait(true);
        IPEndPoint endpoint = IPEndPoint.Parse(await listening.Task.WaitAsync(timeout.Token).ConfigureAwait(true));
        using TcpClient client = new(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(true);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("question\n"), timeout.Token).ConfigureAwait(true);
        NodeEmission input = await emissions.Reader.ReadAsync(timeout.Token).ConfigureAwait(true);
        Assert.Equal("question", Encoding.UTF8.GetString(input.Result.Outputs["value"].Binary.Span));
        NodeExecutionContext reply = ReplyContext(input.Result.Outputs["request"], NodeValue.FromObject("answer"));
        Assert.Equal(EOutcome.Succeeded, (await Action(nodes, "tcp.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
        byte[] response = new byte[7];
        await stream.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(true);
        Assert.Equal("answer\n", Encoding.UTF8.GetString(response));
        Assert.Equal(EOutcome.NotExecuted, (await Action(nodes, "tcp.reply").ExecuteAsync(reply, timeout.Token).ConfigureAwait(true)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await run.ConfigureAwait(true)).Outcome);
        Assert.Equal(0, registry.PendingCount);
    }

    /// <summary>ローカル返信が確認できた後の取消で成功を変更しません。</summary>
    /// <returns>試験が終了するまでの非同期処理。</returns>
    [Fact]
    public async Task CancellationAfterConfirmedTcpReplyKeepsSuccessAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using CancellationTokenSource cancelReply = new();
        IReadOnlyList<INode> nodes = CommunicationNodeRegistration.Create(new TestSecretStore());
        Channel<NodeEmission> emissions = Channel.CreateUnbounded<NodeEmission>();
        TaskCompletionSource<string> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeExecutionContext initial = SocketNodeTests.Context(SocketNodeTests.Settings(new { replyMode = "workflow", maxBytes = 16777216, count = 1 }));
        Task<NodeResult> run = Source(nodes, "tcp.listen").RunAsync(Context(initial, emissions, listening), timeout.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable runLifetime = new TestTaskLifetime(run, timeout).ConfigureAwait(true);
        IPEndPoint endpoint = IPEndPoint.Parse(await listening.Task.WaitAsync(timeout.Token).ConfigureAwait(true));
        using TcpClient client = new(AddressFamily.InterNetwork);
        client.ReceiveBufferSize = 1024;
        await client.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(true);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 42 }, timeout.Token).ConfigureAwait(true);
        NodeEmission input = await emissions.Reader.ReadAsync(timeout.Token).ConfigureAwait(true);
        byte[] payload = new byte[8388608];
        payload[0] = 1;
        payload[^1] = 42;
        NodeExecutionContext reply = ReplyContext(input.Result.Outputs["request"], NodeValue.FromBytes(payload));
        Task<NodeResult> send = Action(nodes, "tcp.reply").ExecuteAsync(reply, cancelReply.Token).AsTask();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sendLifetime = new TestTaskLifetime(send, cancelReply).ConfigureAwait(true);

        // 受信バッファが埋まったまま送信完了を待たないよう、本文も読み取ります。
        byte[]? received = await TcpFrame.ReadAsync(stream, "lengthPrefix", payload.Length, timeout.Token).ConfigureAwait(true);
        NodeResult confirmed = await send.WaitAsync(timeout.Token).ConfigureAwait(true);
        await cancelReply.CancelAsync().ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, confirmed.Outcome);
        Assert.NotNull(received);
        Assert.Equal(payload, received);
        Assert.Equal(EOutcome.Succeeded, input.Result.Outcome);
        Assert.Equal(EOutcome.Succeeded, (await run.ConfigureAwait(true)).Outcome);
    }

    /// <summary>本文の送信中に取り消した場合は結果不明とし、同じ要求に再送しません。</summary>
    /// <returns>本文の先頭だけを書き込んだ時点での取消結果と、返信先の再利用拒否の確認です。</returns>
    [Fact]
    public async Task CancellationDuringTcpReplyLeavesTheHandleConsumedAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using CancellationTokenSource cancelReply = new();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token).ConfigureAwait(true);
        using TcpClient server = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(true);
        using BodyWriteBarrier output = new(server.Client);
        using NetworkStream input = client.GetStream();
        byte[] body = [42, 11, 22, 33, 44];
        TcpReplyWriter writer = new(output, "raw", "lengthPrefix", body.Length, SocketNodeTests.Context(SocketNodeTests.Settings(new { })));
        using PendingReply pending = new("peer", "tcp", writer.WriteAsync, timeout.Token);
        NodeValue payload = NodeValue.FromBytes(body);
        Task<NodeResult> send = pending.RespondAsync(payload, cancelReply.Token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = new TestTaskLifetime(send, cancelReply).ConfigureAwait(true);
        try
        {
            Assert.Equal(body.Length, await output.BodyStarted.WaitAsync(timeout.Token).ConfigureAwait(true));
            byte[] received = new byte[sizeof(int) + 1];
            await input.ReadExactlyAsync(received, timeout.Token).ConfigureAwait(true);
            Assert.Equal(body.Length, BinaryPrimitives.ReadInt32BigEndian(received));
            Assert.Equal(body[0], received[^1]);
            Assert.False(send.IsCompleted);
            Assert.False(pending.Completion.IsCompleted);

            await cancelReply.CancelAsync().ConfigureAwait(true);
            NodeResult result = await send.WaitAsync(timeout.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Unknown, result.Outcome);
            Assert.Equal("tcp.reply.unconfirmed", result.ReasonCode);
            Assert.Equal(result, await pending.Completion.WaitAsync(timeout.Token).ConfigureAwait(true));
            NodeResult retry = await pending.RespondAsync(payload, timeout.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.NotExecuted, retry.Outcome);
            Assert.Equal("reply.unavailable", retry.ReasonCode);
            Assert.Equal(2, output.WriteCount);

            // 長さと本文の先頭以外に、残りの本文や再送フレームが届いていないことを確認します。
            server.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await input.ReadAsync(received, timeout.Token).ConfigureAwait(true));
        }
        finally
        {
            output.Release();
        }
    }

    /// <summary>長さを通常どおり送り、本文の1バイト目を送った後で書き込みの完了を保留します。</summary>
    private sealed class BodyWriteBarrier(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource<int> bodyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;

        /// <summary>本文の書き込みが始まった時点の要求バイト数です。</summary>
        internal Task<int> BodyStarted => bodyStarted.Task;

        /// <summary>長さを含む書き込みの呼び出し回数です。</summary>
        internal int WriteCount => Volatile.Read(ref writes);

        /// <summary>試験が途中で失敗した場合も、書き込み待ちを解除します。</summary>
        internal void Release() => release.TrySetResult();

        /// <summary>送信側の取消を受けるまで、実際の本文の書き込みを途中で止めます。</summary>
        /// <returns>書き込みの完了、または送信側からの取消です。</returns>
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref writes) == 2)
            {
                await base.WriteAsync(buffer[..1], cancellationToken).ConfigureAwait(false);
                bodyStarted.SetResult(buffer.Length);
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                buffer = buffer[1..];
            }
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>同じカタログ内からsourceを取得します。</summary>
    /// <returns>sourceです。</returns>
    private static ISourceNode Source(IReadOnlyList<INode> nodes, string type)
    {
        return (ISourceNode)nodes.Single(node => string.Equals(node.Descriptor.Type, type, StringComparison.Ordinal));
    }

    /// <summary>同じカタログ内からactionを取得します。</summary>
    /// <returns>actionです。</returns>
    private static IActionNode Action(IReadOnlyList<INode> nodes, string type)
    {
        return (IActionNode)nodes.Single(node => string.Equals(node.Descriptor.Type, type, StringComparison.Ordinal));
    }

    /// <summary>実際のendpointと受信値を試験へ渡します。</summary>
    /// <returns>sourceの文脈です。</returns>
    private static NodeSourceContext Context(NodeExecutionContext initial, Channel<NodeEmission> emissions, TaskCompletionSource<string> listening, CancellationToken stopToken = default)
    {
        return new(initial, () => initial, (item, token) => emissions.Writer.WriteAsync(item, token), () => false, (status, _) =>
        {
            if (status.State == ESourceState.Listening)
            {
                listening.TrySetResult(status.Message!);
            }
            return ValueTask.CompletedTask;
        }, stopToken);
    }

    /// <summary>要求と返信値を一件へ固定します。</summary>
    /// <returns>replyの実行文脈です。</returns>
    private static NodeExecutionContext ReplyContext(NodeValue request, NodeValue value)
    {
        return SocketNodeTests.Context(System.Text.Json.JsonSerializer.SerializeToElement(new { })) with
        {
            Inputs = new Dictionary<string, NodeValue>(StringComparer.Ordinal)
            {
                ["request"] = request,
                ["value"] = value,
            },
        };
    }
}
