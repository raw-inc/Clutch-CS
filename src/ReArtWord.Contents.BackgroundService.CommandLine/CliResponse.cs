using System.Text.Json;
using System.Text.Json.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Operational;

namespace ReArtWord.Contents.BackgroundService.CommandLine;

/// <summary>HTTP受付と業務完了を区別した終了コードです。</summary>
internal static class CliResponse
{
    /// <summary>HTTP の成否を確認した後、照会ごとの応答形式を優先して判定します。</summary>
    /// <returns>0 は確認済み、3 は HTTP エラー、4 は非成功または一部成功、5 は未確定です。</returns>
    internal static int Classify(string command, JsonElement response, int httpStatus, string? id = null, JsonObject? body = null)
    {
        if (httpStatus < 200 || 300 <= httpStatus)
        {
            return 3;
        }
        if (httpStatus == 202 || response.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return 5;
        }
        return command switch
        {
            "workflow impact" => CliQueryResponse.Impact(response, id),
            "configuration impact" => CliQueryResponse.Impact(response, ClusterOperationalState.TargetId),
            "update schedules" => CliQueryResponse.Schedules(response),
            "update schedule-status" => CliQueryResponse.ScheduleStatus(response, id),
            "update schedule-operation" or "update schedule-save" or "update schedule-cancel" => CliQueryResponse.ScheduleChange(response),
            "update start" or "update status" or "fleet start" or "fleet status" or "fleet reconcile" => CliQueryResponse.UpdateStatus(response),
            "log retention" => CliQueryResponse.LogRetention(response),
            "script analyze" => CliQueryResponse.ScriptAnalysisResult(response, body),
            "catalog" or "resources history" or "cluster list" or "fleet list" => Collection(response),
            "workflow list" or "workflow query" or "workflow detached" or "workflow detached-query" or "conflict list" or "conflict query"
                or "execution list" or "execution query" or "snapshot list" or "snapshot query" => Collection(response, "entries"),
            "workflow running" or "workflow running-query" => Collection(response, "items"),
            "safety list" or "trace get" => LoadedStates(response),
            _ when response.ValueKind == JsonValueKind.Object => ClassifyObject(command, response, httpStatus),
            _ => 5,
        };
    }

    /// <summary>空の一覧と、配列の欠落や不正な項目を区別します。</summary>
    /// <returns>一覧を取得できれば 0、それ以外は 5。</returns>
    private static int Collection(JsonElement response, string? key = null)
    {
        JsonElement items = response;
        if (key is not null && (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty(key, out items)))
        {
            return 5;
        }
        bool valid = items.ValueKind == JsonValueKind.Array && items.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object);
        return valid ? 0
                     : 5;
    }

    /// <summary>安全設定や追跡設定の読み込みに失敗した場合は、空配列が返っても一覧を取得したことにはなりません。</summary>
    /// <returns>読み込み済みの一覧なら 0、それ以外は 5。</returns>
    private static int LoadedStates(JsonElement response)
    {
        string loaded = "loaded";
        bool ready = response.ValueKind == JsonValueKind.Object && response.TryGetProperty(loaded, out JsonElement marker) && marker.ValueKind == JsonValueKind.True;
        return ready ? Collection(response, "states")
                     : 5;
    }

    /// <summary>操作の段階や結果を示す項目を確認します。</summary>
    /// <returns>操作に対応する終了コードです。</returns>
    private static int ClassifyObject(string command, JsonElement response, int httpStatus)
    {
        string fleetPreview = "fleet preview";
        if (string.Equals(command, fleetPreview, StringComparison.Ordinal))
        {
            return FleetPreview(response);
        }
        string yamlParseCommand = "workflow parse";
        string idKey = "id";
        string nodesKey = "nodes";
        string wiresKey = "wires";
        if (string.Equals(command, yamlParseCommand, StringComparison.Ordinal))
        {
            bool completeDefinition = response.TryGetProperty(idKey, out JsonElement id) && id.ValueKind == JsonValueKind.String
                && response.TryGetProperty(nodesKey, out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array
                && response.TryGetProperty(wiresKey, out JsonElement wires) && wires.ValueKind == JsonValueKind.Array;
            return completeDefinition ? 0
                                      : 5;
        }
        string conflictResolveCommand = "conflict resolve";
        string conflictStatusCommand = "conflict status";
        string operationKey = "operationId";
        if ((string.Equals(command, conflictResolveCommand, StringComparison.Ordinal) || string.Equals(command, conflictStatusCommand, StringComparison.Ordinal))
            && (!response.TryGetProperty(operationKey, out JsonElement operationIdentity) || operationIdentity.ValueKind != JsonValueKind.String
                || !Guid.TryParse(operationIdentity.GetString(), out _)))
        {
            return 5;
        }
        string? expectedState = command switch
        {
            "cluster detach" => "detached",
            "cluster rejoin" => "ready",
            _ => null,
        };
        string workflowGet = "workflow get";
        string compatibility = "workflow compatibility";
        if (string.Equals(command, compatibility, StringComparison.Ordinal))
        {
            string issuesKey = "issues";
            string omittedKey = "issuesOmitted";
            string nextKey = "nextSnapshot";
            if (response.TryGetProperty(issuesKey, out JsonElement issues) && issues.ValueKind == JsonValueKind.Array)
            {
                if (issues.GetArrayLength() != 0)
                {
                    return 4;
                }
                if (response.TryGetProperty(omittedKey, out JsonElement omittedIssues) && omittedIssues.ValueKind == JsonValueKind.True
                    || response.TryGetProperty(nextKey, out JsonElement next) && next.ValueKind == JsonValueKind.String)
                {
                    return 5;
                }
                return 0;
            }
            return 5;
        }
        string detailReason = "detailReason";
        if (string.Equals(command, workflowGet, StringComparison.Ordinal) && response.TryGetProperty(detailReason, out JsonElement omitted) && omitted.ValueKind == JsonValueKind.String)
        {
            return 4;
        }
        string conflictDetail = "conflict detail";
        string conflictKey = "conflict";
        if (string.Equals(command, conflictDetail, StringComparison.Ordinal))
        {
            if (response.TryGetProperty(conflictKey, out JsonElement detail) && detail.ValueKind == JsonValueKind.Object)
            {
                return 0;
            }
            return 4;
        }
        string detachedDetail = "workflow detached-detail";
        string stateKey = "state";
        if (string.Equals(command, detachedDetail, StringComparison.Ordinal))
        {
            if (response.TryGetProperty(stateKey, out JsonElement detailState) && detailState.ValueKind == JsonValueKind.Object)
            {
                return 0;
            }
            return 4;
        }
        string saveKey = "save";
        if (response.TryGetProperty(saveKey, out JsonElement savedResult) && savedResult.ValueKind == JsonValueKind.Object)
        {
            return Classify(command, savedResult, httpStatus);
        }
        string chunkCommand = "workflow definition-chunk";
        string dataKey = "dataBase64";
        if (string.Equals(command, chunkCommand, StringComparison.Ordinal) && response.TryGetProperty(dataKey, out JsonElement data) && data.ValueKind == JsonValueKind.String)
        {
            return 0;
        }
        string networkSet = "network set";
        if (string.Equals(command, networkSet, StringComparison.Ordinal))
        {
            string listeningKey = "listening";
            if (response.TryGetProperty(listeningKey, out JsonElement listening) && listening.ValueKind == JsonValueKind.True)
            {
                return 0;
            }
            return 4;
        }
        string requestStatus = "request status";
        if (string.Equals(command, requestStatus, StringComparison.Ordinal))
        {
            return ClassifyReceipt(response, httpStatus);
        }
        string statusKey = "status";
        if (expectedState is not null)
        {
            bool confirmed = response.TryGetProperty(statusKey, out JsonElement state) && state.ValueKind == JsonValueKind.String && string.Equals(state.GetString(), expectedState, StringComparison.Ordinal);
            return confirmed ? 0
                             : 5;
        }
        string keyRunning = "running";
        if (response.TryGetProperty(keyRunning, out JsonElement running) && running.ValueKind == JsonValueKind.True)
        {
            return 5;
        }
        string keyCompleted = "completed";
        if (response.TryGetProperty(keyCompleted, out JsonElement completed) && completed.ValueKind == JsonValueKind.False)
        {
            return 5;
        }
        string keyLoaded = "loaded";
        if (response.TryGetProperty(keyLoaded, out JsonElement loaded))
        {
            return loaded.ValueKind == JsonValueKind.True ? 0
                                                          : 5;
        }
        string keyOutcome = "outcome";
        if (response.TryGetProperty(keyOutcome, out JsonElement outcome))
        {
            return CliQueryResponse.Outcome(outcome);
        }
        string keyValid = "valid";
        if (response.TryGetProperty(keyValid, out JsonElement valid))
        {
            return valid.ValueKind == JsonValueKind.True ? 0
                                                         : 4;
        }
        string keyComplete = "complete";
        if (response.TryGetProperty(keyComplete, out JsonElement complete))
        {
            return complete.ValueKind == JsonValueKind.True ? 0
                                                            : 4;
        }
        string keyResult = "result";
        if (response.TryGetProperty(keyResult, out JsonElement result))
        {
            return Classify(command, result, httpStatus);
        }
        string keySaved = "saved";
        if (response.TryGetProperty(keySaved, out JsonElement saved))
        {
            if (saved.ValueKind == JsonValueKind.True)
            {
                return 0;
            }
            string keyShared = "shared";
            if (response.TryGetProperty(keyShared, out _))
            {
                int code = 0;
                string[] phases = ["saved", "shared", "snapshot", "activation"];
                foreach (string phase in phases)
                {
                    bool present = response.TryGetProperty(phase, out JsonElement part) && part.ValueKind == JsonValueKind.Object;
                    int current = present && part.TryGetProperty(keyOutcome, out JsonElement state) ? CliQueryResponse.Outcome(state)
                                                                                                    : 5;
                    code = Math.Max(code, current);
                }
                return code;
            }
        }
        return command switch
        {
            "status" or "workflow get" or "network get" or "configuration get" or "resources get" or "log statistics" => 0,
            _ => 5,
        };
    }

    /// <summary>更新計画に必要な操作ID、対象、配布物が含まれているか確認します。</summary>
    /// <returns>有効な計画なら0、不完全な応答なら5。</returns>
    private static int FleetPreview(JsonElement response)
    {
        string operationKey = "operationId", targetsKey = "targets", releaseKey = "release";
        if (response.TryGetProperty(operationKey, out JsonElement operation) && operation.ValueKind == JsonValueKind.String && operation.TryGetGuid(out Guid id) && id != Guid.Empty
            && response.TryGetProperty(targetsKey, out JsonElement targets) && targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() != 0
            && response.TryGetProperty(releaseKey, out JsonElement release) && release.ValueKind == JsonValueKind.Object)
        {
            return 0;
        }
        return 5;
    }

    /// <summary>bridgeの受付完了と内側の業務結果を別々に確認します。</summary>
    /// <returns>確認できた内側結果か未確定を返します。</returns>
    private static int ClassifyReceipt(JsonElement response, int httpStatus)
    {
        string runningKey = "running";
        string replyKey = "reply";
        string outcomeKey = "outcome";
        string valueKey = "value";
        string jsonKey = "json";
        if (!response.TryGetProperty(runningKey, out JsonElement running) || running.ValueKind != JsonValueKind.False
            || !response.TryGetProperty(replyKey, out JsonElement reply) || reply.ValueKind != JsonValueKind.Object
            || !reply.TryGetProperty(outcomeKey, out JsonElement outcome))
        {
            return 5;
        }
        int code = CliQueryResponse.Outcome(outcome);
        if (code != 0)
        {
            return code;
        }
        if (reply.TryGetProperty(valueKey, out JsonElement value) && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(jsonKey, out JsonElement json))
        {
            return Classify(string.Empty, json, httpStatus);
        }
        return 5;
    }

    /// <summary>照会と応答の操作IDを、更新要求を包むデータも含め照合します。</summary>
    /// <returns>含まれる操作IDが同じ場合だけtrueです。</returns>
    internal static bool MatchesOperation(JsonElement response, Guid expected)
    {
        if (response.ValueKind != JsonValueKind.Object)
        {
            return true;
        }
        string key = "operationId";
        if (response.TryGetProperty(key, out JsonElement identity) && (identity.ValueKind != JsonValueKind.String || !Guid.TryParse(identity.GetString(), out Guid actual) || actual != expected))
        {
            return false;
        }
        string saveKey = "save";
        if (response.TryGetProperty(saveKey, out JsonElement save) && !MatchesOperation(save, expected))
        {
            return false;
        }
        string requestKey = "request";
        if (response.TryGetProperty(requestKey, out JsonElement request) && !MatchesOperation(request, expected))
        {
            return false;
        }
        string replyKey = "reply";
        string valueKey = "value";
        string jsonKey = "json";
        if (response.TryGetProperty(replyKey, out JsonElement reply) && reply.ValueKind == JsonValueKind.Object
            && reply.TryGetProperty(valueKey, out JsonElement value) && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(jsonKey, out JsonElement json))
        {
            return MatchesOperation(json, expected);
        }
        return true;
    }
}
