using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Scheduling;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ManagementTransport;

/// <summary>UDP再送・応答照合・受信処理の独立性を確認します。</summary>
public sealed class UdpDispatchTests
{
    /// <summary>実UDPでも、再送ごとに別の断片が失われた応答を復元できます。</summary>
    /// <returns>欠測した応答を同じ要求の再送で補った結果です。</returns>
    [Fact]
    public async Task ReplyRetransmissionRecoversLostFragmentsAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        using UdpClient broadcast = new(new IPEndPoint(IPAddress.Loopback, 0)) { EnableBroadcast = true };
        int calls = 0;
        JsonElement body = JsonSerializer.SerializeToElement(new string('x', 8192));
        pair.Receiver.Received = async (message, _, token) =>
        {
            int parity = (Interlocked.Increment(ref calls) - 1) % 2;
            byte[][] packets = DatagramEncoding.Encode(WireMessage.Reply(message, "receiver", pair.ReceiverId, body), 4194304);
            for (int index = parity; index < packets.Length; index += 2)
            {
                await broadcast.SendAsync(packets[index], new IPEndPoint(IPAddress.Parse("127.255.255.255"), pair.Port), token).ConfigureAwait(false);
            }
        };

        pair.Sender.Start();
        pair.Receiver.Start();
        WireMessage? reply = await pair.Sender.RequestAsync(pair.ToReceiver("read"), pair.ReceiverId).ConfigureAwait(true);
        Assert.NotNull(reply);
        Assert.Equal(body.GetString(), reply.Body.GetString());
        Assert.True(2 <= calls);
    }

    /// <summary>期限後の応答を新しい要求として上位へ渡しません。</summary>
    /// <returns>応答を無視しても、通常の要求と応答は継続できることの確認です。</returns>
    [Fact]
    public async Task OrphanReplyIsNotDispatchedAsARequestAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        TaskCompletionSource unexpected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Sender.Received = (_, _, _) =>
        {
            unexpected.TrySetResult();
            return Task.CompletedTask;
        };

        pair.Receiver.Received = (message, _, token) => pair.Receiver.SendAsync(WireMessage.Reply(message, "receiver", pair.ReceiverId, JsonSerializer.SerializeToElement(true)), token);
        pair.Sender.Start();
        pair.Receiver.Start();
        await pair.Receiver.SendAsync(WireMessage.Reply(pair.ToReceiver("expired"), "receiver", pair.ReceiverId, JsonSerializer.SerializeToElement(true))).ConfigureAwait(true);
        WireMessage? reply = await pair.Sender.RequestAsync(pair.ToReceiver("current"), pair.ReceiverId).ConfigureAwait(true);
        Assert.NotNull(reply);
        await Assert.ThrowsAsync<TimeoutException>(() => unexpected.Task.WaitAsync(TimeSpan.FromMilliseconds(100))).ConfigureAwait(true);
    }

    /// <summary>別実体の応答が先着しても、確認中の要求を終了させません。</summary>
    /// <returns>実体の一致した応答だけで完了した結果です。</returns>
    [Fact]
    public async Task UnexpectedResponderCannotConsumePendingReplyAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        pair.Receiver.Received = async (message, _, token) =>
        {
            await pair.Receiver.SendAsync(WireMessage.Reply(message, "receiver", Guid.NewGuid(), JsonSerializer.SerializeToElement(false)), token).ConfigureAwait(false);
            await Task.Delay(50, token).ConfigureAwait(false);
            await pair.Receiver.SendAsync(WireMessage.Reply(message, "receiver", pair.ReceiverId, JsonSerializer.SerializeToElement(true)), token).ConfigureAwait(false);
        };

        pair.Sender.Start();
        pair.Receiver.Start();
        WireMessage? reply = await pair.Sender.RequestAsync(pair.ToReceiver("read"), pair.ReceiverId).ConfigureAwait(true);
        Assert.NotNull(reply);
        Assert.True(reply.Body.GetBoolean());
    }

    /// <summary>遅い照会の再配送がコールバック枠を増幅せず、完了応答が返ります。</summary>
    /// <returns>同じ配送IDの実UDP再送を一つの実処理へまとめた結果です。</returns>
    [Fact]
    public async Task RetransmissionsShareTheActiveHandlerAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        int calls = 0;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Receiver.Received = async (message, _, token) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(850, token).ConfigureAwait(false);
            await pair.Receiver.SendAsync(new(Guid.NewGuid(), pair.Cluster, "receiver", pair.ReceiverId, "reply", "sender", message.Id, JsonSerializer.SerializeToElement(true), pair.SenderId), token).ConfigureAwait(false);

            // 応答が届くまでhandlerをactiveに保ち、完了後の再配送との競合を試験対象へ混ぜません。
            await release.Task.WaitAsync(token).ConfigureAwait(false);
        };

        pair.Sender.Start();
        pair.Receiver.Start();
        WireMessage request = pair.ToReceiver("slow-read");
        try
        {
            WireMessage? reply = await pair.Sender.RequestAsync(request, pair.ReceiverId).ConfigureAwait(true);
            Assert.NotNull(reply);
            Assert.True(reply.Body.GetBoolean());
            Assert.Equal(1, calls);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /// <summary>新しい通常分割と大きい旧分割を、既存receiverと同じ形式で復元できます。</summary>
    [Theory]
    [InlineData(65536, true)]
    [InlineData(600000, false)]
    public void EncodedPacketsPreserveLegacyFragmentLimits(int size, bool mtuSafe)
    {
        WireMessage message = new(Guid.NewGuid(), "cluster", "sender", Guid.NewGuid(), "read", "target", null, JsonSerializer.SerializeToElement(new string('x', size)));
        byte[][] packets = DatagramEncoding.Encode(message, 4194304);
        Assert.InRange(packets.Length, 1, 512);
        FragmentAssembler assembler = new(4194304, new FixedClock(DateTimeOffset.UnixEpoch));
        byte[]? complete = null;
        foreach (byte[] packet in packets.Reverse())
        {
            if (mtuSafe)
            {
                Assert.InRange(packet.Length, 1, 1472);
            }
            DatagramFragment fragment = JsonSerializer.Deserialize<DatagramFragment>(packet)!;
            Assert.InRange(fragment.Payload.Length, 1, 12000);
            complete = assembler.Add("127.0.0.1", fragment) ?? complete;
        }
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(message), complete);
    }

    /// <summary>一配送の分割パケットを受信開始前に蓄積しても、再送せず本文を復元できます。</summary>
    /// <returns>OS受信キューに対する有限burstの実通信確認です。</returns>
    [Fact]
    public async Task FragmentBurstSurvivesDelayedReceiveLoopAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        TaskCompletionSource<WireMessage> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Receiver.Received = (message, _, _) =>
        {
            received.TrySetResult(message);
            return Task.CompletedTask;
        };

        string payload = new('x', 128 * 1024);
        WireMessage request = pair.ToReceiver("burst") with { Body = JsonSerializer.SerializeToElement(payload) };
        await pair.Sender.SendAsync(request).ConfigureAwait(true);
        pair.Receiver.Start();
        WireMessage observed = await received.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        Assert.Equal(request.Id, observed.Id);
        Assert.Equal(payload, observed.Body.GetString());
    }

    /// <summary>他PC宛ての応答で先頭または後続が欠けても、自分宛ての要求に応答できます。</summary>
    /// <returns>組立枠が無関係な通信で埋まらないことの実UDP確認です。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UnrelatedIncompleteRepliesDoNotBlockRequestsAsync(int deliveredFragment)
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        using UdpClient broadcast = new(new IPEndPoint(IPAddress.Loopback, 0)) { EnableBroadcast = true };
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Receiver.Received = async (message, _, token) =>
        {
            admitted.TrySetResult();
            await pair.Receiver.SendAsync(new(Guid.NewGuid(), pair.Cluster, "receiver", pair.ReceiverId, "reply", "sender", message.Id, JsonSerializer.SerializeToElement(true), pair.SenderId), token).ConfigureAwait(false);
        };

        for (int index = 0; index < 40; index++)
        {
            WireMessage foreign = pair.ToReceiver("reply") with { TargetId = "another-peer", Body = JsonSerializer.SerializeToElement(new string('x', 4096)) };
            byte[][] packets = DatagramEncoding.Encode(foreign, 4194304);
            await broadcast.SendAsync(packets[deliveredFragment], new IPEndPoint(IPAddress.Parse("127.255.255.255"), pair.Port), timeout.Token).ConfigureAwait(true);
        }
        pair.Sender.Start();
        pair.Receiver.Start();
        WireMessage request = pair.ToReceiver("management-probe") with { Body = JsonSerializer.SerializeToElement(new string('m', 4096)) };
        WireMessage? reply = await pair.Sender.RequestAsync(request, pair.ReceiverId, timeout.Token).ConfigureAwait(true);
        Assert.NotNull(reply);
        Assert.True(admitted.Task.IsCompletedSuccessfully);
        Assert.True(reply.Body.GetBoolean());
    }

    /// <summary>同期ブロック中も別メッセージと返信を受信し、停止は実コールバック終了を待ちます。</summary>
    /// <returns>実UDPの独立受信と停止完了の確認です。</returns>
    [Fact]
    public async Task SynchronousCallbackDoesNotBlockMessagesOrRepliesAsync()
    {
        using ManualResetEventSlim release = new(false);
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource heartbeat = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken callbackToken = default;
        bool callbackCompleted = false;
        pair.Receiver.Received = (message, _, token) =>
        {
            string blocked = "blocked";
            if (string.Equals(message.Kind, blocked, StringComparison.Ordinal))
            {
                callbackToken = token;
                entered.TrySetResult();
                release.Wait(CancellationToken.None);
                callbackCompleted = true;
            }
            else
            {
                heartbeat.TrySetResult();
            }
            return Task.CompletedTask;
        };

        pair.Sender.Received = (message, _, token) => pair.Sender.SendAsync(new(Guid.NewGuid(), pair.Cluster, "sender", pair.SenderId, "reply", "receiver", message.Id, JsonSerializer.SerializeToElement(new { confirmed = true }), pair.ReceiverId), token);
        pair.Receiver.Start();
        pair.Sender.Start();
        Task stopping = Task.CompletedTask;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        try
        {
            await pair.Sender.SendAsync(pair.ToReceiver("blocked"), timeout.Token).ConfigureAwait(true);
            await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
            await pair.Sender.SendAsync(pair.ToReceiver("heartbeat"), timeout.Token).ConfigureAwait(true);
            await heartbeat.Task.WaitAsync(timeout.Token).ConfigureAwait(true);
            WireMessage request = new(Guid.NewGuid(), pair.Cluster, "receiver", pair.ReceiverId, "read", "sender", null, JsonSerializer.SerializeToElement(new { }), pair.SenderId);
            WireMessage? reply = await pair.Receiver.RequestAsync(request, pair.SenderId, timeout.Token).ConfigureAwait(true);
            Assert.NotNull(reply);
            Assert.Equal(request.Id, reply.ReplyTo);
            Assert.False(callbackCompleted);
            stopping = pair.Receiver.StopAsync();
            Assert.False(stopping.IsCompleted);
            Assert.True(callbackToken.IsCancellationRequested);
        }
        finally
        {
            release.Set();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
        }
        Assert.True(callbackCompleted);
        await pair.Receiver.StopAsync().ConfigureAwait(true);
    }

    /// <summary>同期完了を繰り返しても登録・cleanup競合で上限や停止を詰まらせません。</summary>
    /// <returns>64件を超える連続完了の確認です。</returns>
    [Fact]
    public async Task SynchronousCompletionsReleaseHandlerCapacityAsync()
    {
        TransportPair pair = await TransportPair.CreateAsync().ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        Channel<int> completed = Channel.CreateUnbounded<int>();
        pair.Receiver.Received = (message, _, _) =>
        {
            completed.Writer.TryWrite(message.Body.GetInt32());
            return Task.CompletedTask;
        };

        pair.Receiver.Start();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        for (int index = 0; index < 80; index++)
        {
            WireMessage message = pair.ToReceiver("probe") with { Body = JsonSerializer.SerializeToElement(index) };
            await pair.Sender.SendAsync(message, timeout.Token).ConfigureAwait(true);
            Assert.Equal(index, await completed.Reader.ReadAsync(timeout.Token).ConfigureAwait(true));
        }
        await pair.Receiver.StopAsync(timeout.Token).ConfigureAwait(true);
    }

    /// <summary>送受信の両端で待受を張り直しても、実行中の要求は一度だけ処理し、元の依頼に応答します。</summary>
    /// <returns>同じ実体への再送と、待受の更新後に届いた応答の照合結果です。</returns>
    [Fact]
    public async Task PendingRequestAndHandlerSurviveNetworkReclassificationAsync()
    {
        // 2 回目の分類確認は、初回の張り直しと次の受信ループ開始を終えた後にしか来ません。
        Guid network = Guid.NewGuid();
        int sending = 0, receiving = 0;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource rebound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        async ValueTask<NetworkProfile?> ObserveAsync(bool sender, CancellationToken token)
        {
            await started.Task.WaitAsync(token).ConfigureAwait(false);
            if (sender)
            {
                Interlocked.Increment(ref sending);
            }
            else
            {
                Interlocked.Increment(ref receiving);
            }
            if (2 <= Volatile.Read(ref sending) && 2 <= Volatile.Read(ref receiving))
            {
                rebound.TrySetResult();
            }
            return new(network, 1);
        }

        TransportPair pair = await TransportPair.CreateAsync(TimeSpan.FromSeconds(20), (_, token) => ObserveAsync(true, token), (_, token) => ObserveAsync(false, token)).ConfigureAwait(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = pair.ConfigureAwait(true);
        int handled = 0;
        using UdpClient broadcast = new(new IPEndPoint(IPAddress.Loopback, 0)) { EnableBroadcast = true };
        IPEndPoint destination = new(IPAddress.Parse("127.255.255.255"), pair.Port);
        TaskCompletionSource acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string body = new('x', 8192);
        pair.Sender.Received = (_, _, _) =>
        {
            started.TrySetResult();
            return Task.CompletedTask;
        };

        pair.Receiver.Received = async (message, _, token) =>
        {
            Interlocked.Increment(ref handled);
            WireMessage reply = WireMessage.Reply(message, "receiver", pair.ReceiverId, JsonSerializer.SerializeToElement(body));
            byte[][] packets = DatagramEncoding.Encode(reply, 4194304);

            // 先頭断片の後に同じソケットで目印を送り、送信側がそれを受信してから両端の分類を確定します。
            await broadcast.SendAsync(packets[0], destination, token).ConfigureAwait(false);
            WireMessage marker = reply with { Id = Guid.NewGuid(), Kind = "marker", ReplyTo = null, Body = JsonSerializer.SerializeToElement(0) };
            await broadcast.SendAsync(DatagramEncoding.Encode(marker, 4194304).Single(), destination, token).ConfigureAwait(false);
            await rebound.Task.WaitAsync(token).ConfigureAwait(false);
            foreach (byte[] packet in packets.Skip(1))
            {
                await broadcast.SendAsync(packet, destination, token).ConfigureAwait(false);
            }

            // 確認応答を受け取るまでは処理中とし、応答と行き違いになった再送も同じ要求として扱います。
            await acknowledged.Task.WaitAsync(token).ConfigureAwait(false);
        };

        pair.Receiver.Start();
        pair.Sender.Start();
        WireMessage request = pair.ToReceiver("rebind");
        WireMessage? result = await pair.Sender.RequestAsync(request, pair.ReceiverId, timeout.Token).ConfigureAwait(true);
        acknowledged.TrySetResult();
        Assert.NotNull(result);
        Assert.Equal(request.Id, result.ReplyTo);
        Assert.Equal(body, result.Body.GetString());
        Assert.Equal(1, Volatile.Read(ref handled));
    }

    /// <summary>外部NIC設定を変更しない二つのループバック endpointです。</summary>
    private sealed class TransportPair(int port, string cluster, Guid senderId, Guid receiverId, UdpTransport sender, UdpTransport receiver) : IAsyncDisposable
    {
        /// <summary>構築に失敗した場合も、確保済みのソケットを解放します。</summary>
        /// <returns>動的ポートと実ループバックNICを使用する通信相手です。</returns>
        // 抑制理由: 成功時は戻り値が所有し、構築失敗時はfinallyで両方を解放します。
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "成功時はTransportPairへ所有権を移し、失敗時はfinallyで両方を解放します。")]
        internal static async Task<TransportPair> CreateAsync(TimeSpan? requestTimeout = null, Func<string, CancellationToken, ValueTask<NetworkProfile?>>? observeSender = null, Func<string, CancellationToken, ValueTask<NetworkProfile?>>? observeReceiver = null)
        {
            using Socket reservation = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            reservation.Bind(new IPEndPoint(IPAddress.Any, 0));
            int port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
            reservation.Close();
            string network = NetworkInterface.GetAllNetworkInterfaces().Single(item => item.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(IPAddress.Loopback))).Id;
            string cluster = Guid.NewGuid().ToString("N");
            Guid senderId = Guid.NewGuid(), receiverId = Guid.NewGuid();
            UdpTransport sender = new(new("sender", "127.0.0.1", "127.255.255.255", port, cluster) { RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10) }, senderId, TimeProvider.System, observeSender);
            UdpTransport? receiver = null;
            bool transferred = false;
            try
            {
                receiver = new(new("receiver", "127.0.0.1", "127.255.255.255", port, cluster), receiverId, TimeProvider.System, observeReceiver);
                sender.Initialize(network);
                receiver.Initialize(network);
                TransportPair pair = new(port, cluster, senderId, receiverId, sender, receiver);
                transferred = true;
                return pair;
            }
            finally
            {
                if (!transferred)
                {
                    await DisposeAsync(receiver, sender).ConfigureAwait(false);
                }
            }
        }

        internal string Cluster
        {
            get;
        } = cluster;

        internal int Port
        {
            get;
        } = port;

        internal Guid SenderId
        {
            get;
        } = senderId;

        internal Guid ReceiverId
        {
            get;
        } = receiverId;

        internal UdpTransport Sender
        {
            get;
        } = sender;

        internal UdpTransport Receiver
        {
            get;
        } = receiver;

        /// <summary>受信先実体を固定した一配送です。</summary>
        /// <returns>副作用を含まない試験メッセージです。</returns>
        internal WireMessage ToReceiver(string kind) => new(Guid.NewGuid(), Cluster, "sender", SenderId, kind, "receiver", null, JsonSerializer.SerializeToElement(new { }), ReceiverId);

        /// <summary>コールバックの完了後に所有ソケットを解放します。</summary>
        /// <returns>二つの実通信の終了です。</returns>
        public ValueTask DisposeAsync() => DisposeAsync(Receiver, Sender);

        /// <summary>受信側の後始末に失敗した場合も、送信側を解放します。</summary>
        /// <returns>確保済みの通信資源の終了です。</returns>
        private static async ValueTask DisposeAsync(UdpTransport? receiver, UdpTransport sender)
        {
            try
            {
                if (receiver is not null)
                {
                    await ((IAsyncDisposable)receiver).DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await ((IAsyncDisposable)sender).DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
