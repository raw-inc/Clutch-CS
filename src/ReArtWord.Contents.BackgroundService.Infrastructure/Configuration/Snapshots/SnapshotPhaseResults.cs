using System.Collections.Concurrent;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;

/// <summary>同じ起動実体が対象を保護している間だけ、準備と適用の結果を要求履歴とは別に保持します。</summary>
internal sealed class SnapshotPhaseResults
{
    /// <summary>実行済みの段階を照会するための読み取り専用操作です。</summary>
    internal static string Inspection => "snapshot.phase-result";
    private readonly ConcurrentDictionary<SnapshotTarget, Reservation> locks = [];

    /// <summary>ノードの一部だけが指定されている場合も、当該ワークフローの保護を確認します。</summary>
    /// <returns>復元処理が対象を所有しているかどうかです。</returns>
    internal bool IsConfigurationLocked(string id) => locks.Keys.Any(target => target.Kind == ESnapshotKind.Configuration && string.Equals(target.Id, id, StringComparison.Ordinal));

    /// <summary>遅れた応答が履歴から消えても、同じ対象に再度書き込まずに済むようにします。</summary>
    /// <returns>この復元操作が取得した対象について、実際に完了した段階の結果です。</returns>
    internal async Task<ClusterResponse> RunAsync(ClusterRequest request, SnapshotStep step, Func<ClusterRequest, SnapshotStep, CancellationToken, Task<ClusterResponse>> run,
        CancellationToken cancellationToken = default){
        string prepare = "snapshot.prepare";
        if (string.Equals(request.Kind, prepare, StringComparison.Ordinal))
        {
            locks.TryAdd(step.Target, new(step.OperationId));
        }
        if (!locks.TryGetValue(step.Target, out Reservation? reservation) || reservation.Owner != step.OperationId)
        {
            string reason = string.Equals(request.Kind, prepare, StringComparison.Ordinal) ? "Snapshot.ScopeLocked"
                                                                                           : "Snapshot.PreparationMissing";
            return new(EOutcome.NotExecuted, Reason: reason);
        }
        string hash = ContractJson.Hash(request);
        if (reservation.Results.TryGetValue(request.Id, out Result? known))
        {
            return known.Read(hash);
        }
        ClusterResponse response = await run(request, step, cancellationToken).ConfigureAwait(false);
        reservation.Results.TryAdd(request.Id, new(hash, response));
        return response;
    }

    /// <summary>所有者の確認と削除を一度に行い、解放後に同じ対象を取得した別の操作には触れません。</summary>
    internal void Release(SnapshotStep step)
    {
        if (locks.TryGetValue(step.Target, out Reservation? reservation) && reservation.Owner == step.OperationId)
        {
            locks.TryRemove(new KeyValuePair<SnapshotTarget, Reservation>(step.Target, reservation));
        }
    }

    /// <summary>元の実体、対象、操作 ID と要求本文の一致を確認します。対象の現在値だけでは成功扱いしません。</summary>
    /// <returns>元の実体に残る応答、または確認不能の理由です。</returns>
    internal Task<ClusterResponse> InspectAsync(ClusterRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Probe probe = request.Payload.Json.Deserialize<Probe>() ?? throw new InvalidDataException("復元結果の照会条件がありません。");
        if (locks.TryGetValue(probe.Target, out Reservation? reservation) && reservation.Owner == probe.OperationId)
        {
            if (reservation.Results.TryGetValue(probe.Id, out Result? result))
            {
                return Task.FromResult(Reply(result.Read(probe.Hash)));
            }
        }
        else if (probe.Release)
        {
            return Task.FromResult(Reply(new(EOutcome.Succeeded)));
        }
        return Task.FromResult(new ClusterResponse(EOutcome.Unknown, Reason: "Snapshot.PhaseUnconfirmed"));
    }

    /// <summary>照会自体の失敗と、復元先で実際に確定した失敗を区別します。</summary>
    /// <returns>確認できた元の応答を含む照会結果です。</returns>
    private static ClusterResponse Reply(ClusterResponse response) => new(EOutcome.Succeeded, NodeValue.FromObject(response));

    /// <summary>以前配送した要求は再送せず、通常の結果照会と、保護中の対象が持つ確認記録を順に調べます。</summary>
    /// <returns>元の段階の応答です。比較は状態の変化を検出するため、復旧のたびに別途実行します。</returns>
    internal static async Task<ClusterResponse> ConfirmAsync(PeerCluster cluster, ClusterRequest request, SnapshotStep step, CancellationToken cancellationToken = default)
    {
        ClusterRequestStatus status = await cluster.QueryRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (status.Running)
        {
            return await RemoteNodeCompletion.ConfirmAsync(cluster, request, new(EOutcome.Unknown, Reason: "Execution.Running"), cancellationToken).ConfigureAwait(false);
        }
        if (status.Response is not null)
        {
            string mismatch = "Execution.RequestMismatch";
            if (string.Equals(status.Response.Reason, mismatch, StringComparison.Ordinal))
            {
                return new(EOutcome.Unknown, Reason: "Snapshot.OperationMismatch");
            }
            return status.Response;
        }
        string release = "snapshot.release";
        Probe probe = new(step.OperationId, step.Target, request.Id, ContractJson.Hash(request), string.Equals(request.Kind, release, StringComparison.Ordinal));
        ClusterRequest query = ClusterRequest.Start(Guid.NewGuid(), Inspection, request.TargetPeerId, request.TargetInstanceId, TimeSpan.FromSeconds(30), NodeValue.FromObject(probe));
        ClusterResponse response = await cluster.InspectAsync(query, cancellationToken).ConfigureAwait(false);
        if (response.Outcome == EOutcome.Succeeded && response.Value?.Json.Deserialize<ClusterResponse>() is { } confirmed)
        {
            return confirmed;
        }
        return new(EOutcome.Unknown, Reason: "Snapshot.PhaseUnconfirmed");
    }

    /// <summary>元の要求と所有者を指定する照会です。</summary>
    private sealed record Probe(Guid OperationId, SnapshotTarget Target, Guid Id, string Hash, bool Release);

    /// <summary>対象の解放と同時に、元の処理結果も破棄します。</summary>
    private sealed class Reservation(Guid owner)
    {
        /// <summary>この対象を保護している復元操作です。</summary>
        internal Guid Owner => owner;

        /// <summary>同じ対象の準備・適用・補償の確認結果です。</summary>
        internal ConcurrentDictionary<Guid, Result> Results
        {
            get;
        } = [];
    }

    /// <summary>同じ内容の再照会に限って返す処理結果です。</summary>
    private sealed record Result(string Hash, ClusterResponse Response)
    {
        /// <summary>同じ要求 ID でも本文が違う場合は結果を返しません。</summary>
        /// <returns>元の処理結果または照合不能の理由です。</returns>
        internal ClusterResponse Read(string fingerprint)
        {
            if (!string.Equals(Hash, fingerprint, StringComparison.Ordinal))
            {
                return new(EOutcome.Unknown, Reason: "Snapshot.OperationMismatch");
            }
            return Response;
        }
    }
}
