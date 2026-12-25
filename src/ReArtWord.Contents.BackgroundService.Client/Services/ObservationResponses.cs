using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Collaboration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution.History;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Overview;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Preview;
using ReArtWord.Contents.BackgroundService.Contracts.Observability;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;

namespace ReArtWord.Contents.BackgroundService.Client.Services;

/// <summary>HTTP応答に含まれる経過時間へ通信時間を加え、ブラウザー内でも同じ計測を続けます。</summary>
internal static class ObservationResponses
{
    /// <summary>日時を表示用に残し、再読込みで完了や採取を新しい出来事にしません。</summary>
    /// <returns>この要求の経過時間を引き継いだ、同じ型の読取り結果です。</returns>
    internal static T? Receive<T>(T? value, Func<TimeSpan, ObservationAge> receive, DateTimeOffset? observedAt, bool mismatched)
    {
        if (value is DashboardPeerSnapshot snapshot)
        {
            return (T)(object)Dashboard(snapshot, receive, observedAt, mismatched);
        }
        if (value is IList<DashboardPeerSnapshot> snapshots)
        {
            for (int index = 0; index < snapshots.Count; index++)
            {
                snapshots[index] = Dashboard(snapshots[index], receive, observedAt, mismatched);
            }
            return value;
        }
        if (value is IList<DiscoveredCluster> clusters && observedAt is { } source)
        {
            for (int index = 0; index < clusters.Count; index++)
            {
                DiscoveredCluster cluster = clusters[index];
                if (cluster.Peers.Any(peer => peer.ObservationAge is null))
                {
                    clusters[index] = cluster with { Peers = cluster.Peers.Select(peer => WithAge(peer, source, receive)).ToArray() };
                }
            }
            return value;
        }
        if (value is IList<PresenceView> presence)
        {
            ApplyPresence(presence, receive);
        }
        if (value is not IList<NodePreviewSnapshot> previews)
        {
            return value;
        }
        for (int index = 0; index < previews.Count; index++)
        {
            NodePreviewSnapshot preview = previews[index];
            previews[index] = preview with { CaptureAge = Read(preview.CaptureAgeTicks, receive) };
        }
        return value;
    }

    /// <summary>最終受信からの経過時間を返さない旧版でも、発見結果を別の Host の時計で判定しません。</summary>
    /// <returns>照合できない未来の受信日時は、新しい観測として扱いません。</returns>
    private static PeerInfo WithAge(PeerInfo peer, DateTimeOffset observed, Func<TimeSpan, ObservationAge> receive)
    {
        if (peer.ObservationAge is not null)
        {
            return peer;
        }
        TimeSpan age = observed - peer.LastSeen;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.MaxValue;
        }
        return peer with { ObservationAge = receive(age) };
    }

    /// <summary>参加表示の残り時間は送信時点の値なので、応答待ちに費やした時間もブラウザーでの期限判定に含めます。</summary>
    private static void ApplyPresence(IList<PresenceView> presence, Func<TimeSpan, ObservationAge> receive)
    {
        for (int index = 0; index < presence.Count; index++)
        {
            PresenceView item = presence[index];
            if (item is null || item.Presence is null || item.RemainingTicks < 0 || item.Sequence is < 1 || item.Sequence is not null && item.PeerInstanceId == Guid.Empty)
            {
                throw new JsonException("参加表示の残り時間または通知順序が不正です。");
            }
            if (item.RemainingTicks is not null)
            {
                presence[index] = item with { ResponseAge = receive(TimeSpan.Zero) };
            }
        }
    }

    /// <summary>一括観測と単体観測に、同じ応答の通信時間を適用します。</summary>
    /// <returns>完了結果とノード診断の経過時間を復元した観測です。</returns>
    private static DashboardPeerSnapshot Dashboard(DashboardPeerSnapshot snapshot, Func<TimeSpan, ObservationAge> receive, DateTimeOffset? observedAt, bool mismatched)
    {
        ExecutionHistoryPage? page = snapshot.Executions;
        if (page is not null)
        {
            page = page with { Entries = page.Entries.Select(view => view with { CompletionAge = Read(view.CompletionAgeTicks, receive) }).ToArray() };
        }

        // 同じ画面でもバッチごとに別の ClientHost が応答します。旧形式で経過時間がない場合は、
        // ほかの応答の時計を使わず、この応答を作った Host の日時だけで差を取ります。
        ObservationAge? confirmation = null;
        if (!mismatched && snapshot.CheckedAt is { } time)
        {
            if (snapshot.ConfirmationAgeTicks is { } ticks)
            {
                if (0 <= ticks)
                {
                    confirmation = receive(TimeSpan.FromTicks(ticks));
                }
            }
            else if (observedAt is { } observed && time <= observed)
            {
                confirmation = receive(observed - time);
            }
        }

        IReadOnlyList<ResourceSample> samples = snapshot.Samples;
        if (snapshot.SampleSeries is { } series)
        {
            try
            {
                samples = DashboardSampleSeries.Decode(series);
            }
            catch (JsonException)
            {
                // 復元できない一台の系列が、同じ応答に含まれる他の PC の稼働確認まで消さないようにします。
                return snapshot with { Problem = "The latest read failed", Samples = [], SampleSeries = null, Health = null, Status = null };
            }
        }
        if (observedAt is { } source && samples.Count != 0)
        {
            // 計測値も同じ Host の時計で表示用に換算されています。差分がないときも、前回の計測からの経過時間で判定します。
            samples = samples.Where(sample => sample.ObservedAt <= source && source - sample.ObservedAt <= TimeSpan.FromMinutes(6))
                .Select(sample => sample with { Age = receive(source - sample.ObservedAt) }).ToArray();
        }
        return snapshot with
        {
            ConfirmationAge = confirmation,
            Samples = samples,
            SampleSeries = null,
            Executions = page,
            NodeExecutions = snapshot.NodeExecutions?.Select(node => node with { CompletionAge = Read(node.CompletionAgeTicks, receive) }).ToArray()
        };
    }

    /// <summary>不正な経過時間を、新しい観測として扱いません。</summary>
    /// <returns>旧形式ならnull、対応する応答なら日時に依存しない計測です。</returns>
    private static ObservationAge? Read(long? ticks, Func<TimeSpan, ObservationAge> receive)
    {
        if (ticks is null)
        {
            return null;
        }
        if (ticks < 0)
        {
            throw new JsonException("観測からの経過時間が不正です。");
        }
        return receive(TimeSpan.FromTicks(ticks.Value));
    }
}
