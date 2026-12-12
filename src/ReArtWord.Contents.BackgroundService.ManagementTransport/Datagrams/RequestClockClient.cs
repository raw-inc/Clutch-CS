using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

/// <summary>送信先Coreへ経過時間を照会し、その時計で表した受付期限を作成します。要求本文とIDは変更しません。</summary>
public sealed class RequestClockClient(TimeProvider clock)
{
    private readonly Dictionary<Guid, Calibration> clocks = [];
    private readonly Dictionary<Guid, TaskCompletionSource<Calibration?>> pending = [];
    private readonly Lock timeGate = new();
    private DateTimeOffset originNow = clock.GetUtcNow();
    private long originTimestamp = clock.GetTimestamp();

    /// <summary>時計の照会結果を再利用できる最長時間です。</summary>
    internal static TimeSpan CalibrationLifetime => TimeSpan.FromMinutes(1);

    /// <summary>時計照会に未対応との応答がある場合だけ旧形式を使います。通信失敗を未対応とみなすと、時計差のある要求を旧形式で送ってしまうためです。</summary>
    /// <returns>元の要求に換算済みの期限を添えたデータです。送信先が未対応の場合はnullです。</returns>
    public async Task<ClockedClusterRequest?> PrepareAsync(ClusterRequest request,
        Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> inspect, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(inspect);
        Calibration calibration = await CalibrateAsync(request, inspect, cancellationToken).ConfigureAwait(false);
        if (calibration.Snapshot is not { } target)
        {
            return null;
        }
        DateTimeOffset sourceNow = CaptureOriginNow();
        TimeSpan remaining = request.ExpiresAt - sourceNow;
        if (request.Admission is { } inherited)
        {
            remaining = inherited.Remaining;
            sourceNow = request.ExpiresAt - remaining;
        }

        // Coreが返した経過時間に、応答受信後の経過時間と要求の残り時間を加えます。
        // Coreが応答してからこちらに届くまでの時間は加えないため、期限はその分だけ早くなります。
        // 通信の遅れによって、本来は期限切れの要求を新たに受け付けることを防ぎます。
        Int128 startBy = (Int128)target.ElapsedTicks + clock.GetElapsedTime(calibration.ReceivedAt).Ticks + remaining.Ticks;
        if (startBy < long.MinValue || long.MaxValue < startBy)
        {
            throw new InvalidDataException("The admission clock is outside its supported range.");
        }
        return new(request, target.InstanceId, (long)startBy, sourceNow);
    }

    /// <summary>同じ実体への一斉送信で照会が集中しないよう、応答を待つ間だけ結果を共有します。</summary>
    /// <returns>送信先の時計と応答を受信した時点です。受付期限は各要求の残り時間から別々に計算します。</returns>
    private async Task<Calibration> CalibrateAsync(ClusterRequest request,
        Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> inspect, CancellationToken cancellationToken = default)
    {
        Guid instance = request.TargetInstanceId;
        while (!cancellationToken.IsCancellationRequested)
        {
            TaskCompletionSource<Calibration?> completion;
            bool owner;
            using (timeGate.EnterScope())
            {
                if (clocks.TryGetValue(instance, out Calibration? cached) && clock.GetElapsedTime(cached.ReceivedAt) < CalibrationLifetime)
                {
                    return cached;
                }
                owner = !pending.TryGetValue(instance, out completion!);
                if (owner)
                {
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending.Add(instance, completion);
                }
            }
            if (!owner)
            {
                try
                {
                    return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
                        ?? throw new IOException("The admission clock response is unconfirmed.");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // 照会元だけが取り消された場合は、残った要求が読み取り専用の照会を引き継ぎます。
                    continue;
                }
            }
            Calibration? result = null;
            try
            {
                result = await InspectClockAsync(request, inspect, cancellationToken).ConfigureAwait(false);
                return result;
            }
            finally
            {
                using (timeGate.EnterScope())
                {
                    pending.Remove(instance);
                    if (result is not null)
                    {
                        Remember(instance, result);
                    }
                }
                if (result is null && cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                }
                else
                {
                    completion.TrySetResult(result);
                }
            }
        }
        throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>照会の通信失敗と、旧版が未対応と明示した場合を区別します。</summary>
    /// <returns>同じ実体の応答を検証した結果です。</returns>
    private async Task<Calibration> InspectClockAsync(ClusterRequest request,
        Func<ClusterRequest, CancellationToken, Task<ClusterResponse>> inspect, CancellationToken cancellationToken = default)
    {
        ClusterRequest probe = new(Guid.NewGuid(), RequestClockSnapshot.Capability, request.TargetPeerId, request.TargetInstanceId, request.ExpiresAt, NodeValue.Null);
        ClusterResponse response = await inspect(probe, cancellationToken).ConfigureAwait(false);
        long receivedAt = clock.GetTimestamp();
        RequestClockSnapshot? snapshot = null;
        string unavailable = "Cluster.InspectionTargetUnavailable";
        if (response.Outcome == EOutcome.Succeeded)
        {
            snapshot = response.Value?.Json.Deserialize<RequestClockSnapshot>(ContractJson.Options);
            if (snapshot is null || snapshot.InstanceId != request.TargetInstanceId || snapshot.ElapsedTicks < 0)
            {
                throw new InvalidDataException("The admission clock could not be verified.");
            }
        }
        else if (response.Outcome != EOutcome.NotExecuted || !string.Equals(response.Reason, unavailable, StringComparison.Ordinal))
        {
            throw new IOException("The admission clock response is unconfirmed.");
        }
        return new(snapshot, receivedAt);
    }

    /// <summary>期限を過ぎた時計を除き、直近の照会結果だけを保持します。</summary>
    private void Remember(Guid instance, Calibration calibration)
    {
        foreach (Guid expired in clocks.Where(pair => CalibrationLifetime <= clock.GetElapsedTime(pair.Value.ReceivedAt)).Select(pair => pair.Key))
        {
            clocks.Remove(expired);
        }
        if (clocks.Count < 256)
        {
            clocks[instance] = calibration;
        }
    }

    /// <summary>OSの時計が戻っても期限切れの要求を再び有効にしないよう、経過時間から求めた日時より前には戻しません。</summary>
    /// <returns>前回からの経過時間を加えた日時と、現在のUTC日時のうち、遅い方です。</returns>
    private DateTimeOffset CaptureOriginNow()
    {
        using (timeGate.EnterScope())
        {
            long timestamp = clock.GetTimestamp();
            DateTimeOffset elapsedNow = originNow + clock.GetElapsedTime(originTimestamp, timestamp);
            DateTimeOffset wallNow = clock.GetUtcNow();
            originNow = elapsedNow;
            if (elapsedNow < wallNow)
            {
                originNow = wallNow;
            }
            originTimestamp = timestamp;
            return originNow;
        }
    }

    /// <summary>照会結果と受信時点の単調時計を保持します。Snapshotがnullの場合は未対応を確認済みです。</summary>
    private sealed record Calibration(RequestClockSnapshot? Snapshot, long ReceivedAt);
}
