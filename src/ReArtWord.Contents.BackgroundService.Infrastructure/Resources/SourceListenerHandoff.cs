using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Resources;

/// <summary>担当の記録が切り替わっても、後任が受信する前に旧担当を止めないようにします。</summary>
internal sealed class SourceListenerHandoff(PeerCluster cluster, SourceSupervisor sources, TimeProvider clock)
{
    private static string Kind => "source.assignment.listening";
    private readonly Channel<Probe[]> requests = Channel.CreateBounded<Probe[]>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest,
    });

    private readonly Dictionary<(string Workflow, string Node), Probe> pending = [];

    /// <summary>全台に個別に割り当てる固定入力では、ほかの Host の参加に伴う引き継ぎは発生しません。</summary>
    /// <returns>担当を一つに絞る選択がある場合だけ true です。</returns>
    internal static bool Applicable(SourceAssignmentCheck check)
        => !check.Plan.Definition.WaitForListenerAssignmentOnRejoin
            && (check.Node.PcExecution == EPcExecutionMode.One || check.Plan.PcSelections![check.Node.Id].Any(SourceAssignmentMembership.UsesResource));

    /// <summary>自動入力がなくなったら照会の結果を破棄します。</summary>
    internal void Clear() => pending.Clear();

    /// <summary>照会の対象は毎回の照合から作り直せるため、通信待ちの間は最新の一覧だけを残します。</summary>
    /// <returns>通常の待ち受けや設定反映を待たせず、後任の受信開始を確認する処理です。</returns>
    internal async Task RunAsync(Func<string, string, SourceAssignmentCheck> lookup, CancellationToken cancellationToken = default)
    {
        cluster.RegisterInspection(Kind, (request, _) =>
        {
            Question? question = request.Payload.Json.Deserialize<Question>();
            bool listening = question is not null && Ready(question, lookup(question.Workflow, question.Node));
            return Task.FromResult(new ClusterResponse(EOutcome.Succeeded, NodeValue.FromObject(listening)));
        });

        await foreach (Probe[] batch in requests.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (Probe probe in batch)
            {
                if (!probe.Confirmed && probe.Membership.IsCurrent() && await CheckAsync(probe, cancellationToken).ConfigureAwait(false))
                {
                    probe.Confirm();
                }
            }
        }
    }

    /// <summary>担当の確定と、同じ有効版で受信できることの両方を求めます。旧担当が継続しているだけの状態は含めません。</summary>
    /// <returns>照会先の起動実体が、指定された割当で既に受信しているかどうかです。</returns>
    private bool Ready(Question question, SourceAssignmentCheck check)
        => check.Assignment is { } assignment && assignment.OperationId == question.Operation
            && string.Equals(check.Plan.Revision, question.Revision, StringComparison.Ordinal)
            && string.Equals(assignment.ChoiceRevision, question.Choice, StringComparison.Ordinal)
            && sources.AdmissionCheck?.Invoke() is null && sources.DependencyCheck?.Invoke(question.Workflow, check.Node) is null
            && sources.Handoff.ListeningSession(check.Plan, check.Node) is not null;

    /// <summary>再確認の対象は、同じ設定で実際に受信しているセッションだけです。待ち受けの新規開始には使いません。</summary>
    internal void Update(Dictionary<(string Workflow, string Node), SourceAssignmentCheck> next,
        IReadOnlyDictionary<(string Workflow, string Node), SourceAssignmentCheck> previous, SourceAssignmentMembership view){
        Dictionary<(string Workflow, string Node), Probe>? needed = null;
        foreach (((string Workflow, string Node) key, SourceAssignmentCheck check) in next)
        {
            if (view.Detached || !previous.TryGetValue(key, out SourceAssignmentCheck old) || !Applicable(check)
                || check.Assignment?.Targets.Any(target => target.InstanceId == cluster.LocalInstanceId) == true
                || sources.Handoff.ListeningSession(check.Plan, check.Node) is not { } session
                || (old.ContinuingSessionId != session && !Rejoining(old, check, view)))
            {
                continue;
            }
            if (check.Assignment is { } assignment)
            {
                Question question = new(key.Workflow, key.Node, check.Plan.Revision, assignment.ChoiceRevision, assignment.OperationId);
                if (!pending.TryGetValue(key, out Probe? probe) || probe.Question != question || probe.Session != session || !probe.Membership.IsCurrent())
                {
                    probe = new(question, session, assignment.Targets, view);
                }
                else if (probe.Confirmed)
                {
                    continue;
                }
                (needed ??= [])[key] = probe;
            }
            next[key] = check with { ContinuingSessionId = session };
        }
        if (needed is not null)
        {
            pending.Clear();
            foreach (KeyValuePair<(string Workflow, string Node), Probe> item in needed)
            {
                pending.Add(item.Key, item.Value);
            }
            requests.Writer.TryWrite([.. needed.Values]);
        }
        else
        {
            pending.Clear();
        }
    }

    /// <summary>単なる履歴切れや設定変更では継続に切り替えません。</summary>
    /// <returns>自分が受信していた入力について、参加者の変更で担当の確認が必要になったかどうかです。</returns>
    private bool Rejoining(SourceAssignmentCheck old, SourceAssignmentCheck check, SourceAssignmentMembership view)
        => old.Assignment is { } saved && saved.Targets.Any(target => target.InstanceId == cluster.LocalInstanceId)
            && (check.Assignment is not null || check.ReasonCode is "source.assignmentMembership" or "source.assignmentConflict"
                || !view.Covers(saved, check.Node.PcExecution, check.Plan.PcSelections![check.Node.Id]));

    /// <summary>保存済みの担当を読み直すだけでは、ソケットの確保に失敗した後任へ引き継いでしまいます。</summary>
    /// <returns>対象の全実体が受信を確認した場合だけ true です。未応答や未対応は次の照合で確認し直します。</returns>
    private async Task<bool> CheckAsync(Probe probe, CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (PeerInfo target in probe.Targets)
            {
                // リソース照会と同じ期限を指定します。期限の経過や応答の欠落を、受信開始とは見なしません。
                ClusterRequest request = new(Guid.NewGuid(), Kind, target.PeerId, target.InstanceId, clock.GetUtcNow().AddSeconds(3), NodeValue.FromObject(probe.Question));
                ClusterResponse response = await cluster.InspectAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.Outcome != EOutcome.Succeeded || response.Value?.Json.ValueKind != JsonValueKind.True)
                {
                    return false;
                }
            }
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SocketException or JsonException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>時刻ではなく、反映版と担当を決めた操作で応答を照合します。</summary>
    private sealed record Question(string Workflow, string Node, string Revision, string Choice, Guid Operation);

    /// <summary>再分断・再起動・セッション交代後には、新しい照会を用意して古い応答を引き継ぎません。</summary>
    private sealed class Probe(Question question, Guid session, IReadOnlyList<PeerInfo> targets, SourceAssignmentMembership membership)
    {
        private int confirmed;
        internal Question Question => question;
        internal Guid Session => session;
        internal IReadOnlyList<PeerInfo> Targets => targets;
        internal SourceAssignmentMembership Membership => membership;
        internal bool Confirmed => Volatile.Read(ref confirmed) != 0;

        /// <summary>応答を受けた処理から次の照合へ結果を渡します。</summary>
        internal void Confirm() => Volatile.Write(ref confirmed, 1);
    }
}
