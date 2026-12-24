using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;

namespace ReArtWord.Contents.BackgroundService.CommandLine;

/// <summary>照会した対象と応答の型に応じて、取得の成否と操作の成否を区別します。</summary>
internal static class CliQueryResponse
{
    private static readonly JsonSerializerOptions options = CreateOptions();

    /// <summary>対象と候補版を確認し、差分の一部しか読めない場合は完全な照会と区別します。</summary>
    /// <returns>差分を取得できれば 0、省略があれば 4、対象や内容を確認できなければ 5。</returns>
    internal static int Impact(JsonElement response, string? target)
    {
        ConfigurationImpactPreview? preview = Read<ConfigurationImpactPreview>(response);
        if (preview is null || string.IsNullOrWhiteSpace(target) || !string.Equals(target, preview.TargetId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(preview.SavedRevision) || string.IsNullOrWhiteSpace(preview.Token)
            || preview.EffectiveRevision is not null && string.IsNullOrWhiteSpace(preview.EffectiveRevision)
            || preview.Differences.Any(item => item is null) || preview.KnownImpacts.Contains(null) || preview.UnknownImpacts.Contains(null))
        {
            return 5;
        }
        return preview.Truncated || preview.Differences.Any(item => item.Omitted) ? 4
                                                                                  : 0;
    }

    /// <summary>一覧は取得の成否を返すため、待機中や失敗した予約も有効な項目です。</summary>
    /// <returns>空配列を含む予約一覧なら 0、読めない項目があれば 5。</returns>
    internal static int Schedules(JsonElement response)
        => Read<UpdateScheduleView[]>(response) is { } views && views.All(Identified) ? 0
                                                                                      : 5;

    /// <summary>更新 ID で照会した予約を、更新本体の結果と照合します。</summary>
    /// <returns>完了成功は 0、確定した非成功は 4、処理中または確認不能なら 5。</returns>
    internal static int ScheduleStatus(JsonElement response, string? id)
    {
        UpdateScheduleView? view = Read<UpdateScheduleView>(response);
        if (view is null || !Identified(view) || !Guid.TryParse(id, out Guid expected) || view.Schedule.Plan.Update.OperationId != expected)
        {
            return 5;
        }

        // 待機中の初期値も NotExecuted です。状態が確定するまでは未実行と断定できません。
        ScheduledUpdate schedule = view.Schedule;
        return schedule.State switch
        {
            EUpdateScheduleState.Cancelled or EUpdateScheduleState.Expired when schedule.Update is null
                && schedule.Outcome is EOutcome.NotExecuted or EOutcome.Cancelled => 4,
            EUpdateScheduleState.Completed when schedule.Update is { Completed: true } update
                && update.Outcome == schedule.Outcome && schedule.Plan.Matches(update.Request) => Outcome(update.Outcome),
            _ => 5,
        };
    }

    /// <summary>予約の保存・取消は、予約した更新とは別の操作です。更新の完了や更新 ID を変更操作の判定に使いません。</summary>
    /// <returns>予約変更自体の結果に対応する終了コードです。</returns>
    internal static int ScheduleChange(JsonElement response)
        => Read<UpdateScheduleResult>(response) is { } change ? Outcome(change.Outcome)
                                                              : 5;

    /// <summary>通常更新と Fleet Update のどちらも、成功の確定には完了通知と元の要求 ID が必要です。</summary>
    /// <returns>更新の結果に対応する終了コードです。元の ID との一致は他の操作と共通の処理で確認します。</returns>
    internal static int UpdateStatus(JsonElement response)
    {
        string completed = "completed", outcome = "outcome";
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty(completed, out JsonElement done)
            || done.ValueKind != JsonValueKind.True || !response.TryGetProperty(outcome, out JsonElement result))
        {
            return 5;
        }
        int code = Outcome(result);
        if (code != 0)
        {
            return code;
        }
        string request = "request", operationId = "operationId";
        bool identified = response.TryGetProperty(request, out JsonElement original) && original.ValueKind == JsonValueKind.Object
            && original.TryGetProperty(operationId, out JsonElement key) && key.ValueKind == JsonValueKind.String
            && Guid.TryParse(key.GetString(), out Guid id) && id != Guid.Empty;
        return identified ? 0
                          : 5;
    }

    /// <summary>段階別に返される操作結果も、予約や更新と同じ終了コードに変換します。</summary>
    /// <returns>結果を示す名称がない場合は 5。</returns>
    internal static int Outcome(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? Outcome(CliStatusConverter<EOutcome>.FromName(value.GetString()!))
                                                   : 5;

    /// <summary>予約の版、管理元、更新 ID がそろっているか確認します。</summary>
    /// <returns>どの予約か確認できれば true。</returns>
    private static bool Identified(UpdateScheduleView? view)
        => view is not null && !string.IsNullOrWhiteSpace(view.Version) && !string.IsNullOrWhiteSpace(view.Schedule.OwnerPeerId)
            && view.Schedule.Plan.Update.OperationId != Guid.Empty;

    /// <summary>確定した結果と確認できない結果を区別します。</summary>
    /// <returns>成功は 0、確定した非成功は 4、未確認なら 5。</returns>
    private static int Outcome(EOutcome? outcome) => outcome switch
    {
        EOutcome.Succeeded => 0,
        EOutcome.Failed or EOutcome.NotExecuted or EOutcome.Cancelled => 4,
        _ => 5,
    };

    /// <summary>保持方針を照会します。各 Peer への反映状況は応答の local で確認します。</summary>
    /// <returns>設定と反映状況を取得できれば 0、応答を読めなければ 5。</returns>
    internal static int LogRetention(JsonElement response)
        => Read<LogRetentionView>(response) is not null ? 0
                                                        : 5;

    /// <summary>構文検査だけを依頼した場合は入出力の型情報が返りません。</summary>
    /// <returns>解析成功は 0、診断ありは 4、要求した解析結果がなければ 5。</returns>
    internal static int ScriptAnalysisResult(JsonElement response, JsonObject? request)
    {
        ScriptAnalysis? analysis = Read<ScriptAnalysis>(response);
        if (analysis is null || string.IsNullOrWhiteSpace(analysis.Fingerprint) || analysis.Diagnostics.Contains(null))
        {
            return 5;
        }
        if (analysis.Diagnostics.Count != 0)
        {
            return 4;
        }
        string syntaxOnly = "syntaxOnly";
        JsonNode? flag = request?.LastOrDefault(pair => string.Equals(pair.Key, syntaxOnly, StringComparison.OrdinalIgnoreCase)).Value;
        return flag?.GetValueKind() == JsonValueKind.True || analysis.Contract is not null ? 0
                                                                                           : 5;
    }

    /// <summary>判定に使えない応答でも、標準出力には受信した JSON を残します。</summary>
    /// <returns>契約に沿った応答、または必須項目の欠落や型の不一致を示す null。</returns>
    private static T? Read<T>(JsonElement response) where T : class
    {
        try
        {
            return response.Deserialize<T>(options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>数値の 0 を Succeeded と解釈したり、同じ項目が二つある応答の片方だけを採用したりしないようにします。</summary>
    /// <returns>CLI の応答確認に限って使う設定です。</returns>
    private static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions settings = new(ContractJson.Options)
        {
            AllowDuplicateProperties = false,
            PropertyNameCaseInsensitive = false,
            NumberHandling = JsonNumberHandling.Strict,
        };

        settings.Converters.Insert(0, new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        settings.Converters.Insert(0, new CliStatusConverter<EOutcome>());
        settings.Converters.Insert(0, new CliStatusConverter<EUpdateScheduleState>());
        settings.MakeReadOnly();
        return settings;
    }
}
