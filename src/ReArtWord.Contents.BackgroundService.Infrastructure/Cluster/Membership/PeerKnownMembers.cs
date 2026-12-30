using System.Data.Common;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;

/// <summary>再起動で失われたPeerを忘れず、過去のReadyは再利用しません。</summary>
internal sealed class PeerKnownMembers(ClusterOptions options, IDurableRepository repository, PeerMembership membership) : IDisposable
{
    private readonly SemaphoreSlim writes = new(1, 1);
    private long savedRevision = -1;
    private string Scope => "peer:" + options.PeerId + ":membership";

    /// <summary>明示離脱だけを保ち、接続状態と時刻は再観測を必要とします。</summary>
    /// <returns>ローカル保持用の情報です。</returns>
    internal static PeerInfo Retained(PeerInfo peer)
    {
        EPeerStatus status = EPeerStatus.Unavailable;
        if (peer.Status == EPeerStatus.Detached)
        {
            status = EPeerStatus.Detached;
        }
        return peer with { Status = status, ReadySince = null, LastSeen = DateTimeOffset.MinValue, LogPort = null, PersistenceStatus = null, ObservationAge = null };
    }

    /// <summary>通常参加より前にローカルの既知集合を戻します。</summary>
    /// <returns>保存状態の確認完了です。</returns>
    public async Task InitializeAsync(bool previouslyInitialized, CancellationToken cancellationToken = default)
    {
        DurableEntry? entry = await repository.ReadAsync(Scope, "known", cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            if (previouslyInitialized)
            {
                throw new InvalidDataException("再起動前の既知Peer集合がありません。旧集合不明のまま通常参加できません。");
            }
            return;
        }
        KnownState? state = entry.Value?.Json.Deserialize<KnownState>();
        if (state is null || state.Format != 1 || state.Peers is null || state.Peers.Any(peer => peer is null || string.IsNullOrWhiteSpace(peer.PeerId) || string.IsNullOrWhiteSpace(peer.HostId) || peer.InstanceId == Guid.Empty || string.Equals(peer.PeerId, options.PeerId, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("保存された既知Peer集合を検証できません。");
        }
        if (state.Peers.Select(peer => peer.PeerId).Distinct(StringComparer.Ordinal).Count() != state.Peers.Count)
        {
            throw new InvalidDataException("既知Peer識別子が重複しています。");
        }
        membership.RestoreKnown(state.Peers);
        savedRevision = membership.KnownRevision;
    }

    /// <summary>最後に保存した集合が、受信済みの参加・離脱をすべて反映しているかを示します。</summary>
    internal bool IsCurrent => Volatile.Read(ref savedRevision) == membership.KnownRevision;

    /// <summary>最新の参加情報を必要とする処理では、保存に成功しても未反映の変更があれば次の通知を待ちます。</summary>
    /// <returns>現在の集合まで保存できたかどうかです。</returns>
    public async ValueTask<bool> FlushAsync(CancellationToken cancellationToken = default)
        => await SaveChangesAsync(cancellationToken).ConfigureAwait(false) && IsCurrent;

    /// <summary>保存先の障害と、保存中に別の参加通知が届いた場合を区別します。</summary>
    /// <returns>今回の書き込みがすべて成功したかどうかです。最新の集合との一致は IsCurrent で確認します。</returns>
    internal async ValueTask<bool> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 書き込み中に次の通知が届いても、保存先の障害ではありません。
            // 追従中の変更は次の受信処理か定期確認に任せ、生存通知を待たせ続けないようにします。
            for (int attempt = 0; attempt < 2 && !IsCurrent; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await SaveAsync(cancellationToken).ConfigureAwait(false))
                {
                    membership.SetLocal(EPeerStatus.Unavailable);
                    return false;
                }
            }
            return true;
        }
        finally
        {
            writes.Release();
        }
    }

    /// <summary>ハートビート時刻を除いた一件を履歴・操作記録なしで保存します。</summary>
    /// <returns>ローカル置換が成立したか。</returns>
    private async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        (long revision, PeerInfo[] peers) = membership.ExportKnown();
        try
        {
            EOutcome result = await repository.WriteLocalSnapshotAsync(Scope, "known", NodeValue.FromObject(new KnownState(1, peers)), cancellationToken).ConfigureAwait(false);
            if (result != EOutcome.Succeeded)
            {
                return false;
            }
            Volatile.Write(ref savedRevision, revision);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or DbException)
        {
            return false;
        }
    }

    /// <summary>共有スナップショットから除外するローカル保存形式です。</summary>
    private sealed record KnownState(int Format, IReadOnlyList<PeerInfo> Peers);

    /// <summary>ローカル置換の同期資源を解放します。</summary>
    public void Dispose() => writes.Dispose();
}
