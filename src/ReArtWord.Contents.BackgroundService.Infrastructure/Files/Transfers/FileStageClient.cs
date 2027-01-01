using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transfers;

/// <summary>補償段階の初回要求を保存し、再開時は操作記録だけを照会します。</summary>
internal sealed class FileStageClient(PeerCluster cluster, FileStageRequests requests)
{
    /// <summary>副作用のない実行地点の検証を一度問い合わせます。</summary>
    /// <returns>検証応答です。</returns>
    public Task<ClusterResponse> InspectAsync(string kind, PeerInfo target, NodeValue payload, CancellationToken cancellationToken = default) => cluster.InspectAsync(new ClusterRequest(Guid.NewGuid(), kind, target.PeerId, target.InstanceId, DateTimeOffset.UtcNow.AddSeconds(30), payload), cancellationToken);

    /// <summary>照会の途中で実処理が終わっても、終了確認と補償の判定には同じ応答を使います。</summary>
    /// <returns>元の実行結果と、実ファイルへのアクセスが終わったことを確認できたかどうかです。</returns>
    internal async Task<(NodeResult Result, bool Finished)> ExecuteTargetAsync(RemoteExecutionRequest request, bool recover, CancellationToken cancellationToken = default)
    {
        NodeResult? execution = null;
        if (!recover)
        {
            execution = await cluster.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            if (execution.Outcome != EOutcome.Unknown)
            {
                return (execution, true);
            }
        }

        // ノードが結果不明を返して終了した場合と、応答自体が届かず実行中かもしれない場合を区別します。
        ClusterRequest command = new(request.DeliveryId, "node.execute", request.TargetPeerId, request.TargetInstanceId, request.ExpiresAt, NodeValue.FromObject(request));
        ClusterRequestStatus status = await cluster.QueryRequestAsync(command, cancellationToken).ConfigureAwait(false);
        if (!status.Running && status.Response?.Value?.Json.Deserialize<NodeResult>() is { } saved && saved.Outcome == status.Response.Outcome)
        {
            return (saved, true);
        }
        return (execution ?? NodeResult.Failure(status.Reason ?? "File.ExecutionUnconfirmed", "元の実行結果を確認できません。", EOutcome.Unknown), false);
    }

    /// <summary>固定実体と期限を記録して一度だけ要求本体を送ります。</summary>
    /// <returns>元段階の完了結果または確認不能。</returns>
    public async Task<ClusterResponse> InvokeAsync(Guid id, string kind, PeerInfo target, NodeValue payload, FileTransactionOperation operation,
        bool abandonUnsent = false, CancellationToken cancellationToken = default){
        try
        {
            ClusterResponse result = await requests.InvokeAsync(id, kind, target, payload, operation, abandonUnsent, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == EOutcome.Unknown)
            {
                System.Diagnostics.Trace.TraceWarning("File stage {0} for {1}/{2} ({3}), save {4}: {5}",
                    kind, target.PeerId, target.InstanceId, id, operation.PendingSaves.GetValueOrDefault(id)?.SaveId, result.Reason);
            }
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Data.Common.DbException or InvalidDataException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("File stage {0} for {1}/{2} ({3}), save {4} could not be confirmed: {5}",
                kind, target.PeerId, target.InstanceId, id, operation.PendingSaves.GetValueOrDefault(id)?.SaveId, error.GetType().Name);
            return new(EOutcome.Unknown, Reason: "File.StageStorageInterrupted");
        }
    }

    /// <summary>段階の一件識別子を元の実行IDから固定します。</summary>
    /// <returns>元操作と段階に固有のID。</returns>
    public static Guid Identity(Guid id, string phase)
        => DerivedOperationIdentity.FromHash(Convert.FromHexString(ContractJson.Hash(new { id, phase })), DerivedIdentityScope.Current);
}
