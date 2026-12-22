using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Synchronization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;

/// <summary>実UDPの断片応答だけを制御し、版一致と完了通知の障害境界を再現します。</summary>
internal sealed class SyncRecoveryPeer : IAsyncDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "contents-sync-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly string clusterId = Guid.NewGuid().ToString("N");
    private readonly Guid instance = Guid.NewGuid();
    private readonly UdpTransport source;
    private readonly UdpClient fragments = new(new IPEndPoint(IPAddress.Loopback, 0)) { EnableBroadcast = true };
    private readonly int port = LargeSynchronizationTests.Port();
    private byte[] payload;
    private readonly ConcurrentDictionary<Guid, SyncManifest> manifests = [];
    private readonly ConcurrentDictionary<(string Sender, Guid Instance, string Kind, Guid Delivery), Lazy<Task<SyncResponse?>>> replies = [];
    private long sequence;
    private int opens;
    private int versionProbes;
    private int completed;
    private string? announcedVersion;
    private Guid? droppedRequest;
    private readonly Lock reads = new();

    /// <summary>実 Peer に、返信内容と欠落を制御できる試験用の相手を接続します。</summary>
    internal SyncRecoveryPeer(RepositorySnapshot snapshot, TimeSpan? requestTimeout = null, TimeProvider? clock = null)
    {
        Directory.CreateDirectory(root);
        Repository = new(Path.Combine(root, "state.db"));
        ClusterOptions options = new(clusterId, "target", "target", "127.0.0.1", "127.255.255.255", port, 1, true, root)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        };

        // 版の照会では返信前に SQLite へ書き込むことがあります。欠落を再現するための短い期限を
        // 通常の照会にも使うと、処理中の返信まで失われたと判定し、一致していた版を確認できません。
        if (requestTimeout is { } limit)
        {
            options = options with { RequestTimeout = limit };
        }
        Target = new(options, Repository, clock) { ReadinessCheck = _ => ValueTask.FromResult(true) };
        source = new(new("source", "127.0.0.1", "127.255.255.255", port, clusterId), instance, TimeProvider.System);
        source.Initialize(NetworkInterface.GetAllNetworkInterfaces().Single(item => item.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(IPAddress.Loopback))).Id);
        source.Received = ReceiveAsync;
        payload = JsonSerializer.SerializeToUtf8Bytes(snapshot);
    }

    /// <summary>検証対象の実参加状態です。</summary>
    internal PeerCluster Target
    {
        get;
    }

    /// <summary>取込とhistoryを観測する実保存です。</summary>
    internal SqliteRepository Repository
    {
        get;
    }

    /// <summary>明示解除するまで全断片応答を失わせます。</summary>
    internal bool DropReads
    {
        get; set;
    }

    /// <summary>最初の配送IDとその再送だけを失わせ、次の同一断片照会には応答します。</summary>
    internal bool DropFirstReadRequest
    {
        get; set;
    }

    /// <summary>一度に届く応答断片数を制限し、大きい送信の末尾欠測を再現します。</summary>
    internal int? MaximumReplyFragments
    {
        get; set;
    }

    /// <summary>特定断片の返信待ちを制御して、往復待ちと応答順序の入替を再現します。</summary>
    internal Func<SyncReadRequest, CancellationToken, Task>? BeforeRead
    {
        get; set;
    }

    /// <summary>指定した試験だけが対応照会へ応答し、それ以外は旧版の無応答を維持します。</summary>
    internal Func<SyncResponse>? ReadCapabilities
    {
        get; set;
    }

    /// <summary>全スナップショットの開始回数です。</summary>
    internal int Opens => Volatile.Read(ref opens);

    /// <summary>通常参加後の版照会にだけ、一時差分または永続差分を返します。</summary>
    internal Func<CancellationToken, Task<string>>? ReadVersion
    {
        get; set;
    }

    /// <summary>同じ要求の再送を除いた版照会の回数です。</summary>
    internal int VersionProbes => Volatile.Read(ref versionProbes);

    /// <summary>検証対象が最後に実通信で通知した現在版です。</summary>
    internal string? AnnouncedVersion => Volatile.Read(ref announcedVersion);

    /// <summary>相手が双方向同期を完了したと通知した回数です。</summary>
    internal int Completed => Volatile.Read(ref completed);

    /// <summary>進行中の転送がない区切りで、次回の転送対象を変更します。</summary>
    internal void SetSnapshot(RepositorySnapshot snapshot) => payload = JsonSerializer.SerializeToUtf8Bytes(snapshot);

    /// <summary>現在値と履歴の初回確認を済ませ、通常参加後の試験を開始できるようにします。</summary>
    /// <returns>同じ実体との初回同期の完了です。</returns>
    internal async Task EstablishAsync(CancellationToken cancellationToken = default)
    {
        while (Completed == 0)
        {
            await AnnounceAsync(await Repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>相手側で初回同期の終了処理が残っていても、生存通知を続けて版比較の開始を確認します。</summary>
    /// <returns>実通信で版照会を受け取った時点です。</returns>
    internal async Task AnnounceUntilVersionProbeAsync(string digest, CancellationToken cancellationToken = default)
    {
        int previous = VersionProbes;
        do
        {
            await AnnounceAsync(digest, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
        while (VersionProbes == previous);
    }

    /// <summary>実通信を開始します。</summary>
    /// <returns>起動完了です。</returns>
    internal async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await Target.StartAsync(cancellationToken).ConfigureAwait(false);
        source.Start();
    }

    /// <summary>相手の現在の版・状態を通知します。</summary>
    /// <returns>実UDPへの送信です。</returns>
    internal Task AnnounceAsync(string digest, EPeerStatus status = EPeerStatus.Ready, CancellationToken cancellationToken = default)
    {
        PeerInfo peer = new("source", instance, "source", "127.0.0.1", port, status, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        return source.SendAsync(new(Guid.NewGuid(), clusterId, "source", instance, "hello", null, null,
            JsonSerializer.SerializeToElement(new PeerAnnouncement(peer, digest, null, null, Interlocked.Increment(ref sequence)))), cancellationToken);
    }

    /// <summary>元の実体を固定した同期専用要求を送ります。</summary>
    /// <returns>同期応答です。</returns>
    internal Task<SyncResponse> SendAsync<T>(string kind, T body, CancellationToken cancellationToken = default)
        => SendAsync(Guid.NewGuid(), kind, body, cancellationToken);

    /// <summary>同じ配送 ID の要求を、最初の応答を受け取った後でも実際のピアへ再送できます。</summary>
    /// <returns>指定した配送 ID に対する同期応答です。</returns>
    internal async Task<SyncResponse> SendAsync<T>(Guid deliveryId, string kind, T body, CancellationToken cancellationToken = default)
    {
        WireMessage? reply = await source.RequestAsync(new(deliveryId, clusterId, "source", instance, kind, "target", null,
            JsonSerializer.SerializeToElement(body), Target.LocalInstanceId), Target.LocalInstanceId, cancellationToken).ConfigureAwait(false);
        return reply?.Body.Deserialize<SyncResponse>() ?? throw new IOException("The fixture did not receive a synchronization response.");
    }

    /// <summary>相手からの同期を開始する固定マニフェストです。</summary>
    /// <returns>全内容のハッシュを持つマニフェストです。</returns>
    internal SyncManifest Offer()
    {
        SyncManifest manifest = new(Guid.NewGuid(), "source", instance, "target", Target.LocalInstanceId, payload.LongLength,
            Convert.ToHexString(SHA256.HashData(payload)), DateTimeOffset.UtcNow.AddSeconds(30));
        manifests[manifest.Id] = manifest;
        return manifest;
    }

    /// <summary>試験用のピアが要求を受け取ったときの応答を作ります。</summary>
    /// <returns>旧版と同様に送信ごとに異なる ID を付けた応答です。返信しない場合は null です。</returns>
    internal async Task<WireMessage?> CreateReplyAsync(WireMessage message, CancellationToken cancellationToken = default)
    {
        // UDP では応答が相手に届くまでに同じ要求が再送されます。版照会時に書き込みを行う試験もあるため、
        // 回数だけでなく処理結果も共有し、再送には最初の応答を返します。
        // GetOrAdd は値の生成処理を複数回呼ぶことがあるため、辞書に登録された Lazy だけを実行します。
        Task<SyncResponse?> pending = message.Kind switch
        {
            "sync.version" or "sync.open" or "sync.close" => replies.GetOrAdd(
                (message.SenderId, message.InstanceId, message.Kind, message.Id),
                _ => new(() => HandleAsync(message, cancellationToken))).Value,

            // 断片の欠落や読み取りの再開は、再送のたびにその時点の設定で判定します。
            _ => HandleAsync(message, cancellationToken),
        };
        SyncResponse? response = await pending.ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }
        return new(Guid.NewGuid(), clusterId, "source", instance, "reply", message.SenderId, message.Id,
            JsonSerializer.SerializeToElement(response), message.InstanceId);
    }

    /// <summary>要求に応じて試験用の状態を更新します。</summary>
    /// <returns>応答の内容です。未対応の要求や意図的に破棄する要求には応答しません。</returns>
    private async Task<SyncResponse?> HandleAsync(WireMessage message, CancellationToken cancellationToken = default)
    {
        switch (message.Kind)
        {
            case "hello":
                Volatile.Write(ref announcedVersion, message.Body.Deserialize<PeerAnnouncement>()?.Digest);
                return null;
            case "sync.capabilities" when ReadCapabilities is { } capabilities:
                return capabilities();
            case "sync.version" when ReadVersion is { } readVersion:
                Interlocked.Increment(ref versionProbes);
                return new(Version: await readVersion(cancellationToken).ConfigureAwait(false));
            case "sync.open":
                Interlocked.Increment(ref opens);
                return new(Offer());
            case "sync.read":
                using (reads.EnterScope())
                {
                    if (DropFirstReadRequest)
                    {
                        droppedRequest ??= message.Id;
                    }
                    if (DropReads || (DropFirstReadRequest && droppedRequest == message.Id))
                    {
                        return null;
                    }
                }
                SyncReadRequest request = message.Body.Deserialize<SyncReadRequest>()!;
                if (!manifests.ContainsKey(request.Id))
                {
                    return new(Reason: "Sync.SessionUnavailable");
                }
                if (BeforeRead is not null)
                {
                    await BeforeRead(request, cancellationToken).ConfigureAwait(false);
                }
                return new(Chunk: new(request.Id, request.Offset, payload.AsSpan(checked((int)request.Offset), request.Length).ToArray()));
            case "sync.close":
                if (message.Body.Deserialize<SyncCloseRequest>()?.Completed == true)
                {
                    Interlocked.Increment(ref completed);
                }
                return new();
            default:
                return null;
        }
    }

    /// <summary>再送への返信にも、指定された断片数の制限を適用します。</summary>
    /// <returns>応答の送信が完了するまでの処理です。</returns>
    private async Task ReceiveAsync(WireMessage message, string address, CancellationToken cancellationToken = default)
    {
        WireMessage? reply = await CreateReplyAsync(message, cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            return;
        }
        if (MaximumReplyFragments is int maximum)
        {
            foreach (byte[] packet in DatagramEncoding.Encode(reply, 4194304).Take(maximum))
            {
                await fragments.SendAsync(packet, new IPEndPoint(IPAddress.Parse("127.255.255.255"), port), cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await source.SendAsync(reply, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>所有プロセス内通信を停止してからローカル試験データを解放します。</summary>
    /// <returns>終了確認です。</returns>
    public async ValueTask DisposeAsync()
    {
        await ((IAsyncDisposable)Target).DisposeAsync().ConfigureAwait(false);
        await ((IAsyncDisposable)source).DisposeAsync().ConfigureAwait(false);
        fragments.Dispose();
        Directory.Delete(root, true);
    }
}
