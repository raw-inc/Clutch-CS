using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Synchronization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;

/// <summary>同じ配送の再送と、別の要求による再照合を区別します。</summary>
public sealed class SyncRedeliveryTests
{
    /// <summary>応答を受け取れずに再送しても、版照会に仕込んだ更新は一度しか実行しません。</summary>
    /// <returns>再送時の応答と、別の配送・別の実体からの照会結果の確認です。</returns>
    [Fact]
    public async Task VersionRedeliveryReplaysTheResultWithoutRepeatingTheWriteAsync()
    {
        SyncRecoveryPeer peer = new(new([], []));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        int writes = 0;
        peer.ReadVersion = _ => Task.FromResult(Interlocked.Increment(ref writes).ToString(System.Globalization.CultureInfo.InvariantCulture));
        WireMessage request = Request(peer, "sync.version", Guid.Empty);
        WireMessage first = Assert.IsType<WireMessage>(await peer.CreateReplyAsync(request));
        WireMessage repeated = Assert.IsType<WireMessage>(await peer.CreateReplyAsync(request));
        Assert.NotEqual(first.Id, repeated.Id);
        Assert.Equal(request.Id, repeated.ReplyTo);
        Assert.Equal("1", first.Body.Deserialize<SyncResponse>()?.Version);
        Assert.Equal("1", repeated.Body.Deserialize<SyncResponse>()?.Version);
        Assert.Equal(1, writes);
        Assert.Equal(1, peer.VersionProbes);

        Assert.Equal("2", (await ResponseAsync(peer, request with { Id = Guid.NewGuid() })).Version);
        Assert.Equal("3", (await ResponseAsync(peer, request with { InstanceId = Guid.NewGuid() })).Version);
        Assert.Equal("1", (await ResponseAsync(peer, request)).Version);
        Assert.Equal(3, writes);
        Assert.Equal(3, peer.VersionProbes);
    }

    /// <summary>初回の照会が完了する前に同じ要求が届いても、更新を二重に開始しません。</summary>
    /// <returns>両方の応答が同じ照会結果を参照することを確認します。</returns>
    [Fact]
    public async Task OverlappingDeliveriesShareOneProbeAsync()
    {
        TaskCompletionSource<string> version = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SyncRecoveryPeer peer = new(new([], [])) { ReadVersion = _ => version.Task };
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        WireMessage request = Request(peer, "sync.version", Guid.Empty);
        Task<WireMessage?> first = peer.CreateReplyAsync(request);
        Task<WireMessage?> second = peer.CreateReplyAsync(request);
        version.SetResult("ready");
        WireMessage?[] replies = await Task.WhenAll(first, second);
        Assert.All(replies, reply => Assert.Equal("ready", reply?.Body.Deserialize<SyncResponse>()?.Version));
        Assert.Equal(1, peer.VersionProbes);
    }

    /// <summary>開始と終了はそれぞれ一度だけ数え、再送には同じマニフェストを返します。</summary>
    /// <returns>要求種別と配送 ID ごとの同期回数の確認です。</returns>
    [Fact]
    public async Task OpenAndCloseAreCountedOncePerDeliveryAndKindAsync()
    {
        SyncRecoveryPeer peer = new(new([], []));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        SyncManifest offered = peer.Offer();
        WireMessage open = Request(peer, "sync.open", offered);
        SyncManifest manifest = Assert.IsType<SyncManifest>((await ResponseAsync(peer, open)).Manifest);
        Assert.Equal(manifest, (await ResponseAsync(peer, open)).Manifest);
        Assert.Equal(1, peer.Opens);

        // 配送 ID が同じでも、開始と完了は別の要求です。
        WireMessage close = Request(peer, "sync.close", new SyncCloseRequest(manifest.Id, offered.Id, true)) with { Id = open.Id };
        Assert.NotNull(await peer.CreateReplyAsync(close));
        Assert.NotNull(await peer.CreateReplyAsync(close));
        Assert.Equal(1, peer.Completed);

        WireMessage next = open with { Id = Guid.NewGuid() };
        SyncManifest other = Assert.IsType<SyncManifest>((await ResponseAsync(peer, next)).Manifest);
        Assert.NotEqual(manifest.Id, other.Id);
        Assert.Equal(2, peer.Opens);
        WireMessage incomplete = Request(peer, "sync.close", new SyncCloseRequest(other.Id, offered.Id, false));
        Assert.NotNull(await peer.CreateReplyAsync(incomplete));
        Assert.Equal(1, peer.Completed);
    }

    /// <summary>断片の応答を失わせる試験では同一配送の再送にも、その時点の障害条件を適用します。</summary>
    /// <returns>読取り結果で欠落や復旧を隠さないことを確認します。</returns>
    [Fact]
    public async Task RepeatedChunkReadsStillHonorFaultInjectionAsync()
    {
        SyncRecoveryPeer peer = new(new([], []));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        WireMessage read = Request(peer, "sync.read", new SyncReadRequest(peer.Offer().Id, 0, 1));
        Assert.NotNull((await ResponseAsync(peer, read)).Chunk);
        peer.DropReads = true;
        Assert.Null(await peer.CreateReplyAsync(read));
        peer.DropReads = false;
        Assert.NotNull((await ResponseAsync(peer, read)).Chunk);
    }

    /// <summary>実際のピアでは、同じ配送 ID で再照会しても途中で確定した変更を観測できます。</summary>
    /// <returns>実 UDP での現在版の再取得と操作履歴の確認です。</returns>
    [Fact]
    public async Task RealPeerReadsCurrentVersionAgainWithoutAddingHistoryAsync()
    {
        SyncRecoveryPeer peer = new(new([], []));
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await peer.StartAsync(deadline.Token);
        await peer.EstablishAsync(deadline.Token);
        Guid delivery = Guid.NewGuid();
        string original = await peer.Repository.GetSharedVersionAsync(deadline.Token);
        Assert.Equal(original, (await peer.SendAsync(delivery, "sync.version", Guid.Empty, deadline.Token)).Version);

        Assert.Equal(EOutcome.Succeeded, (await peer.Repository.ApplyBatchAsync(Guid.NewGuid(), [new("workflow:delivery", "value", null, NodeValue.FromObject(42))], deadline.Token)).Outcome);
        string current = await peer.Repository.GetSharedVersionAsync(deadline.Token);
        Assert.NotEqual(original, current);
        RepositorySnapshot before = await peer.Repository.ExportAsync(deadline.Token);
        Assert.Equal(current, (await peer.SendAsync(delivery, "sync.version", Guid.Empty, deadline.Token)).Version);
        RepositorySnapshot after = await peer.Repository.ExportAsync(deadline.Token);
        Assert.Equal(before.Receipts.Select(item => item.OperationId).Order(), after.Receipts.Select(item => item.OperationId).Order());
    }

    /// <summary>検証対象から試験用ピアに届く要求を組み立てます。</summary>
    /// <returns>再配送時にはそのまま再利用できる要求です。</returns>
    private static WireMessage Request<T>(SyncRecoveryPeer peer, string kind, T body)
        => new(Guid.NewGuid(), peer.Target.LocalClusterId, peer.Target.LocalPeerId, peer.Target.LocalInstanceId, kind, "source", null, JsonSerializer.SerializeToElement(body));

    /// <summary>再送時も元の要求に対して返信されることを確認します。</summary>
    /// <returns>同期応答の本文です。</returns>
    private static async Task<SyncResponse> ResponseAsync(SyncRecoveryPeer peer, WireMessage request)
    {
        WireMessage reply = Assert.IsType<WireMessage>(await peer.CreateReplyAsync(request).ConfigureAwait(true));
        Assert.Equal(request.Id, reply.ReplyTo);
        Assert.Equal(request.InstanceId, reply.TargetInstanceId);
        return Assert.IsType<SyncResponse>(reply.Body.Deserialize<SyncResponse>());
    }
}
