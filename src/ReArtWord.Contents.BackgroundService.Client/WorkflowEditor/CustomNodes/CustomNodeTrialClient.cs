using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>テスト値、履歴、ブレークポイントはこの編集画面でだけ保持します。</summary>
internal sealed class CustomNodeTrialClient(ManagementApi api)
{
    private readonly List<TrialResult> history = [];
    private string? cluster, peer;
    private Guid id;
    private (Guid Instance, Guid Session)? received;

    internal Dictionary<string, string> Inputs
    {
        get;
    } = new(StringComparer.Ordinal);

    internal ScriptPause? Pause
    {
        get; private set;
    }

    internal bool Running => id != Guid.Empty;

    internal bool Sending
    {
        get; private set;
    }

    internal IReadOnlyList<TrialResult> History => history;

    internal TrialResult? Latest
    {
        get; private set;
    }

    /// <summary>コードや入力値が変わったときは直前の値を現在の結果として表示しません。</summary>
    internal void Reset() => Latest = null;

    /// <summary>選択した実体に開始要求を一度だけ送り、同じ実行の状態を照会します。</summary>
    /// <returns>終了した試験の状態です。切断後に別の実体では再実行しません。</returns>
    internal async Task RunAsync(CustomNodeProject project, string clusterId, PeerInfo target, string[]? points, Action changed, CancellationToken cancellationToken = default)
    {
        Dictionary<string, NodeValue> values = CustomNodeTestValues.Arguments(project.Analysis!.Contract!, Inputs);
        Latest = null;
        ScriptTrialState state = await ExecuteAsync(project, clusterId, target, values, points, changed, cancellationToken).ConfigureAwait(true);
        NodeResult result = state.Result!;
        string key = "value";
        string output = result.Outputs.TryGetValue(key, out NodeValue? value) ? Display(value)
                                                                              : result.Message ?? result.ReasonCode ?? result.Route;
        string arguments = string.Join(", ", values.Select(pair => ScriptInputPorts.Argument(pair.Key) + " = " + Display(pair.Value)));
        Latest = new(result.Outcome, target.PeerId, arguments, output);
        history.Insert(0, Latest);
        if (12 < history.Count)
        {
            history.RemoveAt(history.Count - 1);
        }
    }

    /// <summary>単発試験と保存済みケースで同じ開始・停止経路を使い、比較には表示用に省略する前の値を渡します。</summary>
    /// <returns>選択した実体が返した終了結果です。</returns>
    internal async Task<ScriptTrialState> ExecuteAsync(CustomNodeProject project, string clusterId, PeerInfo target, IReadOnlyDictionary<string, NodeValue> values, string[]? points, Action changed, CancellationToken cancellationToken = default)
    {
        if (Running)
        {
            throw UiError.InvalidOperation("custom.rejected");
        }
        cluster = clusterId;
        peer = target.PeerId;
        id = Guid.NewGuid();
        Guid? prior = received is { } last && last.Instance == target.InstanceId ? last.Session
                                                                                 : null;
        ScriptTrialRequest request = new(id, target.InstanceId, project, values, points, prior);
        try
        {
            changed();
            bool accepted = await api.PostForPeerAsync<bool>("/api/v2/scripts/trials/start", request, peer, cluster, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (!accepted)
            {
                throw UiError.InvalidOperation("custom.rejected");
            }
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(350));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                ScriptTrialState? state = await api.GetForPeerAsync<ScriptTrialState>("/api/scripts/trials/" + id, peer, cluster, cancellationToken).ConfigureAwait(true);
                if (state is null || state.SessionId != id)
                {
                    throw UiError.InvalidOperation("custom.unconfirmed");
                }
                if (state.Result is not null)
                {
                    received = (target.InstanceId, id);
                    return state;
                }
                if (Pause?.Sequence != state.Pause?.Sequence)
                {
                    Pause = state.Pause;
                    changed();
                }
            }
            throw UiError.InvalidOperation("custom.unconfirmed");
        }
        finally
        {
            id = Guid.Empty;
            Pause = null;
        }
    }

    /// <summary>停止回を添えて送るので、古い応答が次の停止回を再開することはありません。</summary>
    /// <returns>指示の受付結果です。</returns>
    internal async Task<bool> ControlAsync(string action, CancellationToken cancellationToken = default)
    {
        if (!Running || Sending)
        {
            return false;
        }
        Sending = true;
        try
        {
            ScriptTrialCommand command = new(id, Pause?.Sequence ?? 0, action);
            return await api.PostForPeerAsync<bool>("/api/v2/scripts/trials/control", command, peer, cluster, cancellationToken: cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            Sending = false;
        }
    }

    /// <summary>単体テストの出力が大きくても、結果一覧の描画量を制限します。</summary>
    /// <returns>短い結果、またはバイト数です。</returns>
    private static string Display(NodeValue value)
    {
        if (value.Kind == EValueKind.Binary)
        {
            return FormattableString.Invariant($"{value.Binary.Length} bytes");
        }
        string text = value.Json.GetRawText();
        return text.Length <= 512 ? text
                                  : text[..512] + "…";
    }

    /// <summary>画面に表示する直近の入力と結果です。</summary>
    internal sealed record TrialResult(EOutcome Outcome, string Peer, string Arguments, string Value);
}
