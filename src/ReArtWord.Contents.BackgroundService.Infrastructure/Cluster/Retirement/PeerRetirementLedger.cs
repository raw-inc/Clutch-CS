using System.Collections.Concurrent;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;

/// <summary>退役は離脱や一時停止と異なり、後で古い参加記録が届いても取り消しません。</summary>
internal sealed class PeerRetirementLedger(PeerCluster cluster, PeerMembership membership, IDurableRepository repository, TimeSpan requestTimeout)
{
    // 操作ごとに追記します。分断した両側で同じ Peer を退役させても、互いの証拠を上書きしません。
    internal string Scope => "membership.retired:" + cluster.LocalClusterId;
    private string Witnesses => "peer:" + cluster.LocalPeerId + ":retired:" + cluster.LocalClusterId;
    private static string ProofKind => "membership.retired.read";
    private readonly ConcurrentDictionary<string, Decision> records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Decision> pending = new();
    private readonly Lock changes = new();
    private readonly ConcurrentDictionary<string, byte> inquiries = new(StringComparer.Ordinal);
    private string? observed;
    private RetiredIds identifiers = new([]);

    /// <summary>読み手が通知中の一覧を変更せずに差し替える単位です。</summary>
    private sealed record RetiredIds(string[] Values);

    /// <summary>退役した Peer の識別子を、管理通信と発見専用の通知で共有します。</summary>
    internal IReadOnlyList<string> Ids => Volatile.Read(ref identifiers).Values;

    /// <summary>同じ Peer ID は新しい実体や別の Host でも再利用させません。</summary>
    /// <returns>退役の記録があるかどうかです。</returns>
    internal bool Contains(string peer) => records.ContainsKey(peer);

    /// <summary>電源予定などが、廃棄した Host を暗黙に起動しないようにします。</summary>
    /// <returns>このクラスタで最後の担当が退役した Host なら true です。</returns>
    internal bool RetiredHost(string host)
        => !records.IsEmpty && records.Any(item => string.Equals(item.Value.Request.Target.HostId, host, StringComparison.Ordinal))
            && !cluster.GetPeers().Any(item => string.Equals(item.HostId, host, StringComparison.Ordinal) && !Contains(item.PeerId));

    /// <summary>通常の通知形式を保ったまま、退役があるクラスタだけに確認用の一覧を送ります。</summary>
    /// <returns>発見通知の完了です。</returns>
    internal async Task AnnounceAsync(UdpTransport transport, WireMessage hello, int port, CancellationToken cancellationToken = default)
    {
        if (Contains(cluster.LocalPeerId))
        {
            return;
        }
        await DiscoveryProtocol.AnnounceAsync(transport, hello, port, cancellationToken).ConfigureAwait(false);
        if (Ids.Count != 0)
        {
            try
            {
                await RetirementNotice.SendAsync(transport, hello, port, Ids, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException)
            {
                // 補助通知は次の周期でも送ります。送信できなくても正常な参加者を停止させません。
                System.Diagnostics.Trace.TraceWarning("Retirement notice: {0}", error.Message);
            }
        }
    }

    /// <summary>通常の配送と同期は拒否しますが、旧機が通知元の実体と退役の記録を確認する照会は許可します。</summary>
    /// <returns>クラスタでの受付を継続できる要求なら true です。</returns>
    internal bool Accepts(WireMessage message)
    {
        if (Contains(cluster.LocalPeerId))
        {
            return false;
        }
        if (!Contains(message.SenderId))
        {
            return true;
        }
        string inspection = "inspect";
        if (!string.Equals(message.Kind, inspection, StringComparison.Ordinal))
        {
            return false;
        }
        string? kind = message.Body.Deserialize<ClusterRequest>()?.Kind;
        return string.Equals(kind, ProofKind, StringComparison.Ordinal) || string.Equals(kind, PeerRuntimeCapabilities.Kind, StringComparison.Ordinal);
    }

    /// <summary>自動参加に先立って、確定済みの退役と、分断からの復帰時に確認した記録を復元します。</summary>
    /// <returns>管理・同期要求を受け付ける前の確認です。</returns>
    internal async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cluster.RegisterInspection(ProofKind, (request, _) =>
        {
            Decision? record = records.GetValueOrDefault(request.Payload.Json.GetString() ?? string.Empty);
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(record)));
        });

        cluster.RegisterTransientHandler(RetirementNotice.Kind, ObserveAsync);
        await LoadAsync(Witnesses, cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>変更のない巡回では退役記録の本文を読み直しません。</summary>
    /// <returns>確定済みの操作だけを参加状態に反映します。</returns>
    internal async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!pending.IsEmpty)
        {
            foreach (Decision item in pending.Values)
            {
                await RememberAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }
        string? stamp = null;
        if (repository is ISharedChangeStamp changes)
        {
            stamp = await changes.ReadSharedChangeStampAsync(cancellationToken).ConfigureAwait(false);
            if (stamp is not null && string.Equals(stamp, Volatile.Read(ref observed), StringComparison.Ordinal))
            {
                return;
            }
        }
        await LoadAsync(Scope, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref observed, stamp);
    }

    /// <summary>後日の再取込みでも、以前の通常参加を根拠に退役を解除しません。</summary>
    /// <returns>退役済み集合への反映です。</returns>
    private async Task LoadAsync(string scope, CancellationToken cancellationToken = default)
    {
        string format = "N";
        foreach (DurableEntry item in await repository.ListAsync(scope, cancellationToken).ConfigureAwait(false))
        {
            if (item.Value?.Json.Deserialize<Decision>(ContractJson.Options) is not { } record || !Valid(record)
                || !string.Equals(record.Request.OperationId.ToString(format), item.Key, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Peer の退役記録を確認できません。");
            }
            Apply(record);
        }
    }

    /// <summary>退役の通知は再確認のきっかけにだけ使い、送信元の同じ起動実体から保存結果を取得します。</summary>
    /// <returns>旧 DB で復帰した当事者も、同期で上書きされないローカル記録に確認結果を残します。</returns>
    internal async Task ObserveAsync(string sender, Guid instance, NodeValue value, CancellationToken cancellationToken = default)
    {
        if (Contains(sender) || instance == cluster.LocalInstanceId || value.Json.Deserialize<string[]>() is not { } retired)
        {
            return;
        }
        foreach (string peer in retired)
        {
            // 参加通知より先に届いた一覧は次の周期で確認します。未確認の送信元の通知を根拠に、
            // 遠隔照会を始めたり、再起動後にも残る参加制限を作ったりしません。
            if (string.IsNullOrWhiteSpace(peer) || Contains(peer) || string.Equals(sender, peer, StringComparison.Ordinal)
                || !membership.Snapshot().Any(item => item.InstanceId == instance && string.Equals(sender, item.PeerId, StringComparison.Ordinal)
                    && PeerStatusRules.CanParticipate(item.Status)) || !inquiries.TryAdd(peer, 0))
            {
                continue;
            }
            try
            {
                ClusterRequest query = ClusterRequest.Start(ProofKind, sender, instance, requestTimeout, NodeValue.FromObject(peer));
                WireMessage? reply = await cluster.ExchangeAsync("inspect", sender, instance, JsonSerializer.SerializeToElement(query), cancellationToken).ConfigureAwait(false);
                if (reply?.Body.Deserialize<ClusterResponse>() is { Outcome: EOutcome.Succeeded, Value: { } payload }
                    && payload.Json.Deserialize<Decision>(ContractJson.Options) is { } decision && Valid(decision)
                    && string.Equals(decision.Request.Target.PeerId, peer, StringComparison.Ordinal))
                {
                    pending.TryAdd(decision.Request.OperationId, decision);
                    Apply(decision);
                    await RememberAsync(decision, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                inquiries.TryRemove(peer, out _);
            }
        }
    }

    /// <summary>旧機には共有状態を再配布しません。自分の退役も再起動前にローカルへ記録します。</summary>
    /// <returns>書き込めなかった場合は受信を再開せず、次の巡回で同じ確認記録を保存します。</returns>
    private async Task RememberAsync(Decision decision, CancellationToken cancellationToken = default)
    {
        Guid operation = decision.Request.OperationId;
        EOutcome result = await repository.WriteLocalSnapshotAsync(Witnesses, operation.ToString("N"), NodeValue.FromObject(decision), cancellationToken).ConfigureAwait(false);
        if (result == EOutcome.Succeeded)
        {
            pending.TryRemove(operation, out _);
        }
    }

    /// <summary>異なるクラスタや当事者自身が作成した記録を受理しません。</summary>
    /// <returns>対象と確定時の参加者が特定できる記録かどうかです。</returns>
    internal bool Valid(Decision record)
        => record.Request is { OperationId: var id, Target: { } target } && id != Guid.Empty && target.InstanceId != Guid.Empty
            && string.Equals(target.ClusterId, cluster.LocalClusterId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(target.PeerId)
            && !string.IsNullOrWhiteSpace(target.HostId) && !string.IsNullOrWhiteSpace(record.Request.Confirmation)
            && record.Members is not null && 0 < record.Members.Length && record.Members.Contains(record.Coordinator, StringComparer.Ordinal)
            && !record.Members.Contains(target.PeerId, StringComparer.Ordinal);

    /// <summary>参加一覧から外す前に、次の生存通知を拒否する条件を固定します。</summary>
    private void Apply(Decision decision)
    {
        string peer = decision.Request.Target.PeerId;
        using Lock.Scope held = changes.EnterScope();
        if (records.TryAdd(peer, decision))
        {
            membership.Retire(peer);
            Volatile.Write(ref identifiers, new RetiredIds(records.Keys.Order(StringComparer.Ordinal).ToArray()));
        }
    }

    /// <summary>退役対象、確定時の担当と参加範囲です。既存の確認待ち操作の参加者とは独立しています。</summary>
    internal sealed record Decision(PeerRetirementRequest Request, string Coordinator, string[] Members);
}
