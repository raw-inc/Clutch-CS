using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;

/// <summary>復元を始める前に、候補がなかった対象も含め、選択結果を要求の順番で固定します。</summary>
internal sealed record SnapshotRestorePlan(PeerInfo[] Members, SnapshotRecord?[]? Candidates)
{
    /// <summary>日時指定でも、復元前の退避や後から届いた履歴を次の照会で選び直さないようにします。</summary>
    /// <returns>参加者と、履歴保守後も復旧に使える選択済みの本文です。</returns>
    internal static SnapshotRestorePlan Create(SnapshotRestoreRequest request, PeerInfo[] members, IReadOnlyList<SnapshotRecord> available)
    {
        SnapshotRecord?[] candidates = new SnapshotRecord?[request.Selections.Count];
        for (int index = 0; index < candidates.Length; index++)
        {
            SnapshotSelection selection = request.Selections[index];
            if (selection.Excluded)
            {
                continue;
            }
            if (selection.SnapshotId is not null)
            {
                candidates[index] = available.FirstOrDefault(snapshot => string.Equals(snapshot.Id, selection.SnapshotId, StringComparison.Ordinal));
            }
            else
            {
                candidates[index] = available.Where(snapshot => SnapshotNodeSelection.Covers(snapshot, selection.Target) && snapshot.CapturedAt <= request.At)
                    .OrderByDescending(snapshot => snapshot.CapturedAt).FirstOrDefault();
            }
        }
        return new(members, candidates);
    }

    /// <summary>以前の開始記録には参加者しかないため、後から現在の候補を補いません。</summary>
    /// <returns>当初の参加者と選択結果です。形式を確認できない記録では復元を進めません。</returns>
    internal static SnapshotRestorePlan? Read(JsonElement? context, int count)
    {
        if (context is { ValueKind: JsonValueKind.Array } original)
        {
            return new(original.Deserialize<PeerInfo[]>()!, null);
        }
        if (context is { ValueKind: JsonValueKind.Object } saved && saved.Deserialize<SnapshotRestorePlan>() is { Members: not null, Candidates: not null } plan
            && plan.Candidates.Length == count)
        {
            return plan;
        }
        return null;
    }

    /// <summary>以前の版でも、適用を始める前に全対象の準備要求を保存しています。日時からの再選択は行いません。</summary>
    /// <returns>当時の要求を同じ対象・実体まで確認できた場合だけ、その本文を返します。</returns>
    internal async Task<SnapshotStep?> ReadPreparedAsync(SnapshotRequestDelivery delivery, Guid operationId, SnapshotTarget target, CancellationToken cancellationToken = default)
    {
        string kind = "snapshot.prepare";
        Guid id = WorkflowStore.PhaseId(operationId, ContractJson.Hash(new { target, phase = "prepare" }));
        ClusterRequest? request = await delivery.ReadOriginalAsync("cluster:snapshot-requests", id, cancellationToken).ConfigureAwait(false);
        if (request is null || !string.Equals(request.Kind, kind, StringComparison.Ordinal)
            || !string.Equals(request.TargetPeerId, target.PeerId, StringComparison.Ordinal)
            || !Members.Any(peer => peer.InstanceId == request.TargetInstanceId && string.Equals(peer.PeerId, target.PeerId, StringComparison.Ordinal)))
        {
            return null;
        }
        SnapshotStep? step = DerivedIdentityPayload.Read(request.Payload.Json).Value.Deserialize<SnapshotStep>();
        if (step?.OperationId != operationId || step.Target != target)
        {
            return null;
        }
        return step;
    }
}
