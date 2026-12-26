using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;

namespace ReArtWord.Contents.BackgroundService.Nodes.Scripting.Debugging;

/// <summary>試験の一回だけを所有し、ワークフローの実行・待受・他の試験から独立して停止します。</summary>
public sealed class ScriptTrials : IAsyncDisposable
{
    /// <summary>期待する例外の判定に、表示用に短縮したメッセージや実行環境のエラーを使わないようにします。</summary>
    /// <returns>例外の型とメッセージを含む短い診断です。</returns>
    internal static string Describe(Runtime.Observability.ExceptionDiagnostic error, JsonElement response, Action<string> onThrown)
    {
        string property = "thrown";
        if (response.TryGetProperty(property, out JsonElement origin) && origin.ValueKind == JsonValueKind.String)
        {
            switch (origin.GetString())
            {
                case "invoke" when error.InnerExceptions is [{ } cause, ..]:
                    error = cause;
                    onThrown(error.Type);
                    break;
                case "entry":
                    onThrown(error.Type);
                    break;
            }
        }
        string description = string.IsNullOrEmpty(error.Message) ? error.Type
                                                                 : error.Type + ": " + error.Message;
        return description.Length <= 512 ? description
                                         : description[..512] + "…";
    }

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Trial> trials = [];
    private readonly CancellationTokenSource shutdown = new();
    private bool closing;

    // ブラウザーは実行中も定期的に照会します。応答を待てなくなった場合に子を放置しないための期限です。
    private static TimeSpan Lease => TimeSpan.FromSeconds(15);

    /// <summary>要求 ID と対象実体の検査後に一回だけ開始します。管理コマンド自体の再送は通常の受付台帳が拒否します。</summary>
    /// <returns>新たに試験を開始したかです。</returns>
    public bool Start(ScriptTrialRequest request, NodeRegistry registry, string peer, Guid instance)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(registry);
        if (request.Project is null || request.Inputs is null || request.Inputs.Values.Any(value => value is null)
            || request.OperationId == Guid.Empty || request.InstanceId != instance || instance == Guid.Empty
            || 128 < request.Breakpoints?.Count || request.Breakpoints?.Any(item => string.IsNullOrEmpty(item) || 144 < item.Length) == true)
        {
            return false;
        }
        NodeDefinition script;
        try
        {
            script = request.Project.Bind(new("trial", CustomNodeProject.DefinitionType, default, request.Inputs));
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or JsonException)
        {
            return false;
        }
        if (registry.Find(script.Type) is not ScriptNode implementation || implementation.Validate(script).Count != 0
            || request.Project.Analysis!.Contract!.Arguments.Any(item => !item.Value.Optional && !request.Inputs.ContainsKey(ScriptInputPorts.Name(item.Key))))
        {
            return false;
        }
        NodeExecutionContext context = new(request.OperationId, request.OperationId, "custom-trial", request.Project.Analysis.Fingerprint, script.Id, peer, script.Settings, request.Inputs, TimeProvider.System);
        using (gate.EnterScope())
        {
            if (closing || trials.ContainsKey(request.OperationId) || 4 <= trials.Values.Count(item => item.Lifetime is not null))
            {
                return false;
            }

            // 連続実行では受信済みの結果だけで 32 件の枠を使い切ります。照会への応答は途中で
            // 失われ得るため、次の要求で受領を確認して初めて枠を返し、二重実行を防ぐ ID は残します。
            if (request.ReceivedSessionId is { } received && trials.TryGetValue(received, out Trial? previous) && previous.ResultRead)
            {
                previous.Result = null;
                previous.ExceptionType = null;
            }
            if (32 <= trials.Values.Count(item => item.Lifetime is not null || item.Result is not null))
            {
                return false;
            }
            ScriptPauseChannel? channel = request.Breakpoints is null ? null
                                                                      : new(request.Breakpoints);
            Trial trial = new(channel);
            trials.Add(request.OperationId, trial);
            trial.Completion = RetainAsync(request.OperationId, ExecuteAsync(implementation, context, trial, shutdown.Token), shutdown.Token);
            return true;
        }
    }

    /// <summary>コードや入力を含む実行コンテキストは、結果の照会待ちへ持ち越しません。</summary>
    /// <returns>一回の実行結果の確定です。</returns>
    private async Task ExecuteAsync(ScriptNode implementation, NodeExecutionContext context, Trial trial, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        active.CancelAfter(Lease);
        trial.Lifetime = active;
        NodeResult result;
        try
        {
            result = await Task.Run(() => implementation.RunAsync(context, trial.Channel, name => trial.ExceptionType = name, active.Token), active.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or IOException or ArgumentException or JsonException or FormatException
            or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            result = NodeResult.Failure("script.trial.unconfirmed", "テスト結果を確認できませんでした。", EOutcome.Unknown);
        }
        using (gate.EnterScope())
        {
            trial.Result = result;
            trial.Lifetime = null;
        }
    }

    /// <summary>応答が届かなかった場合の再照会と、受領後に同じ開始要求が届いた場合の重複判定を保護します。</summary>
    /// <returns>実行終了から照会期限までの待機です。</returns>
    private async Task RetainAsync(Guid id, Task running, CancellationToken cancellationToken = default)
    {
        await running.ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        using (gate.EnterScope())
        {
            trials.Remove(id);
        }
    }

    /// <summary>操作を発行した画面からの照会で、実行中の試験だけの生存期限を更新します。</summary>
    /// <returns>停止位置または完了結果です。</returns>
    public ScriptTrialState Read(Guid id)
    {
        using (gate.EnterScope())
        {
            Trial trial = trials[id];
            if (trial.Result is not null)
            {
                trial.ResultRead = true;
                return new(id, null, trial.Result, trial.ExceptionType);
            }
            if (trial.Lifetime is null)
            {
                throw new KeyNotFoundException();
            }
            trial.Lifetime.CancelAfter(Lease);
            return new(id, trial.Channel?.Read(), null);
        }
    }

    /// <summary>試験の停止と、画面で確認した一時停止回への操作を区別します。</summary>
    /// <returns>指示を受け付けたかです。子プロセスの終了は結果照会で確認します。</returns>
    public bool Control(ScriptTrialCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        using (gate.EnterScope())
        {
            if (!trials.TryGetValue(command.SessionId, out Trial? trial) || trial.Lifetime is null)
            {
                return false;
            }
            switch (command.Action)
            {
                case "stop":
                    trial.Lifetime.Cancel();
                    return true;
                case "step":
                case "continue":
                    bool step = command.Action is "step";
                    return trial.Channel?.Resume(command.Sequence, step) == true;
                default:
                    return false;
            }
        }
    }

    /// <summary>Core 終了時に実行環境を破棄する前に、子プロセスの停止を待ちます。</summary>
    /// <returns>全試験の停止確認です。</returns>
    // 抑制理由: IAsyncDisposable の契約で、外部からの取消ではなく自分が所有する試験を停止します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW510", Justification = "IAsyncDisposable の固定署名です。")]
    public async ValueTask DisposeAsync()
    {
        Trial[] pending;
        using (gate.EnterScope())
        {
            if (closing)
            {
                return;
            }
            closing = true;
            pending = trials.Values.ToArray();
            trials.Clear();
        }
        await shutdown.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(pending.Select(item => item.Completion)).ConfigureAwait(false);
        shutdown.Dispose();
    }

    /// <summary>同時実行した他の試験とはプロセスも停止指示も共有しません。</summary>
    private sealed record Trial(ScriptPauseChannel? Channel)
    {
        internal CancellationTokenSource? Lifetime
        {
            get; set;
        }

        internal bool ResultRead
        {
            get; set;
        }

        internal string? ExceptionType
        {
            get; set;
        }

        internal NodeResult? Result
        {
            get; set;
        }

        internal Task Completion
        {
            get; set;
        } = Task.CompletedTask;
    }
}
