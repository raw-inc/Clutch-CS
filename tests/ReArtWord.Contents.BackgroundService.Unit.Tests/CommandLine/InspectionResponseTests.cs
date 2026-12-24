using System.Text.Json;
using System.Text.Json.Nodes;
using ReArtWord.Contents.BackgroundService.CommandLine;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>照会ごとに、終了コードを確定できる条件と不完全な応答の扱いを検証します。</summary>
public sealed class InspectionResponseTests
{
    /// <summary>同じ未実行でも、開始待ちと開始しないことが確定した予約では終了コードが異なります。</summary>
    [Theory]
    [InlineData(EUpdateScheduleState.Waiting, EOutcome.NotExecuted, 5)]
    [InlineData(EUpdateScheduleState.Starting, EOutcome.Unknown, 5)]
    [InlineData(EUpdateScheduleState.Running, EOutcome.Succeeded, 5)]
    [InlineData(EUpdateScheduleState.Unconfirmed, EOutcome.Unknown, 5)]
    [InlineData(EUpdateScheduleState.Expired, EOutcome.NotExecuted, 4)]
    [InlineData(EUpdateScheduleState.Cancelled, EOutcome.NotExecuted, 4)]
    [InlineData(EUpdateScheduleState.Cancelled, EOutcome.Succeeded, 5)]
    [InlineData(EUpdateScheduleState.Completed, EOutcome.Succeeded, 0)]
    [InlineData(EUpdateScheduleState.Completed, EOutcome.Failed, 4)]
    [InlineData(EUpdateScheduleState.Completed, EOutcome.NotExecuted, 4)]
    [InlineData(EUpdateScheduleState.Completed, EOutcome.Cancelled, 4)]
    [InlineData(EUpdateScheduleState.Completed, EOutcome.Unknown, 5)]
    public void IndividualStatusRequiresAFinalState(EUpdateScheduleState state, EOutcome outcome, int expected)
    {
        UpdateScheduleView view = InspectionSamples.View(state, outcome);
        Assert.Equal(expected, Status(view));
    }

    /// <summary>配布物や対象が異なる結果は、ID が同じでも予約した更新の結果ではありません。</summary>
    [Fact]
    public void CompletionRequiresTheOriginalRequestAndConsistentOutcome()
    {
        UpdateScheduleView view = InspectionSamples.View();
        ScheduledUpdate schedule = view.Schedule;
        ClusterUpdateStatus update = schedule.Update!;
        ClusterUpdateRequest request = update.Request;
        ClusterUpdateStatus?[] invalid =
        [
            null,
            update with { Completed = false },
            update with { Outcome = EOutcome.Failed },
            update with { Request = request with { OperationId = InspectionSamples.ChangeId } },
            update with { Request = request with { PeerIds = ["other"] } },
            update with { Request = request with { Manifest = request.Manifest with { ReleaseId = "other" } } },
        ];

        foreach (ClusterUpdateStatus? status in invalid)
        {
            Assert.Equal(5, Status(view with { Schedule = schedule with { Update = status } }));
        }
        Assert.Equal(5, Status(view with { Version = " " }));
        Assert.Equal(5, Status(view with { Schedule = schedule with { OwnerPeerId = "" } }));
        Assert.Equal(5, Classify("update schedule-status", view, InspectionSamples.ChangeId.ToString("D")));
        Assert.Equal(5, Classify("update schedule-status", view));
    }

    /// <summary>通常更新と Fleet Update でも、完了と元の要求の両方を確認せずに成功とは判定しません。</summary>
    [Theory]
    [InlineData("update start")]
    [InlineData("update status")]
    [InlineData("fleet start")]
    [InlineData("fleet status")]
    [InlineData("fleet reconcile")]
    public void UpdatesRequireCompletionAndRequestIdentity(string command)
    {
        var request = new { operationId = InspectionSamples.UpdateId };
        Assert.Equal(0, Classify(command, new { request, completed = true, outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { request, outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { request, completed = false, outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { completed = true, outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { request = new { operationId = Guid.Empty }, completed = true, outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { request, completed = true, outcome = "unknown" }));
        Assert.Equal(4, Classify(command, new { request, completed = true, outcome = "failed" }));
    }

    /// <summary>予約変更の成否は予約の中にある更新 ID や更新結果とは独立しています。</summary>
    [Theory]
    [InlineData(EOutcome.Succeeded, 0)]
    [InlineData(EOutcome.Failed, 4)]
    [InlineData(EOutcome.NotExecuted, 4)]
    [InlineData(EOutcome.Cancelled, 4)]
    [InlineData(EOutcome.Unknown, 5)]
    public void ScheduleChangesReportOnlyTheirOwnOutcome(EOutcome outcome, int expected)
    {
        UpdateScheduleView cancelled = InspectionSamples.View(EUpdateScheduleState.Cancelled, EOutcome.NotExecuted);
        UpdateScheduleResult response = new(outcome, cancelled);
        Assert.Equal(expected, Classify("update schedule-operation", response, InspectionSamples.ChangeId.ToString("D")));
        Assert.Equal(expected, Classify("update schedule-cancel", response));
        Assert.Equal(expected, Classify("update schedule-save", response with { View = InspectionSamples.View(EUpdateScheduleState.Waiting, EOutcome.NotExecuted) }));
        Assert.Equal(4, Status(cancelled));
    }

    /// <summary>一覧では各予約の成否を集計しません。途中に壊れた項目があれば確認不能です。</summary>
    [Fact]
    public void SchedulesMustBeAnArrayOfIdentifiableReservations()
    {
        UpdateScheduleView failed = InspectionSamples.View(outcome: EOutcome.Failed);
        UpdateScheduleView waiting = InspectionSamples.View(EUpdateScheduleState.Waiting, EOutcome.NotExecuted);
        Assert.Equal(0, Classify("update schedules", Array.Empty<UpdateScheduleView>()));
        Assert.Equal(0, Classify("update schedules", new[] { failed, waiting }));
        Assert.Equal(5, Classify("update schedules", new[] { failed, null }));
        Assert.Equal(5, Classify("update schedules", new[] { waiting, failed with { Version = "" } }));
        Assert.Equal(5, Classify("update schedules", failed));
        Assert.Equal(5, Classify("update schedules", new[] { new { version = "v" } }));
    }

    /// <summary>必須項目が欠けた予約を既定値で補って成功扱いしません。</summary>
    [Theory]
    [InlineData("state")]
    [InlineData("outcome")]
    [InlineData("plan")]
    [InlineData("peerInstances")]
    [InlineData("ownerPeerId")]
    public void IncompleteSchedulesAreNotSuccessful(string property)
    {
        JsonObject view = JsonSerializer.SerializeToNode(InspectionSamples.View(), ContractJson.Options)!.AsObject();
        JsonObject schedule = view["schedule"]!.AsObject();
        Assert.True(schedule.Remove(property));
        Assert.Equal(5, Classify("update schedule-status", view, InspectionSamples.UpdateId.ToString("D")));
        Assert.Equal(5, Classify("update schedules", new[] { view }));
    }

    /// <summary>予約の状態は名前で受け取ります。数値、項目の重複、未知の結果を成功として扱いません。</summary>
    [Theory]
    [InlineData("""{"outcome":0,"view":null}""")]
    [InlineData("""{"outcome":"0","view":null}""")]
    [InlineData("""{"outcome":"failed","outcome":"succeeded","view":null}""")]
    [InlineData("""{"outcome":"unexpected","view":null}""")]
    [InlineData("""{"outcome":"succeeded,succeeded","view":null}""")]
    public void InvalidChangeOutcomeStaysUnknown(string json)
    {
        Assert.Equal(5, CliResponse.Classify("update schedule-operation", JsonSerializer.Deserialize<JsonElement>(json), 200));
    }

    /// <summary>複数の状態名を合成して完了や成功を作り出さないことを確認します。</summary>
    [Theory]
    [InlineData("state", "starting,running")]
    [InlineData("outcome", "succeeded,succeeded")]
    public void CombinedStatusNamesNeverConfirmAnUpdate(string field, string value)
    {
        JsonObject view = JsonSerializer.SerializeToNode(InspectionSamples.View(), ContractJson.Options)!.AsObject();
        view["schedule"]![field] = value;
        Assert.Equal(5, Classify("update schedule-status", view, InspectionSamples.UpdateId.ToString("D")));
        Assert.Equal(5, Classify("update schedules", new[] { view }));
    }

    /// <summary>初回反映では有効版がなくても、照会した対象・候補版・トークンは必要です。</summary>
    [Theory]
    [InlineData("workflow impact", "one #?")]
    [InlineData("workflow impact", "11111111-1111-4111-8111-111111111111")]
    [InlineData("configuration impact", "cluster-operational")]
    public void ImpactKeepsTheComparisonSeparateFromActivation(string command, string target)
    {
        ConfigurationImpactPreview preview = InspectionSamples.Impact(target);
        string? id = command switch { "workflow impact" => target, _ => null };
        Assert.Equal(0, Classify(command, preview, id));
        Assert.Equal(0, Classify(command, preview with { Differences = [], EffectiveRevision = null }, id));
        Assert.Equal(0, Classify(command, preview with { UnsavedCandidate = true }, id));
        Assert.Equal(4, Classify(command, preview with { Truncated = true }, id));
        Assert.Equal(4, Classify(command, preview with { Differences = [new("/secret", null, null, true)] }, id));
        Assert.Equal(5, Classify(command, preview with { TargetId = "another" }, id));
        Assert.Equal(5, Classify(command, preview with { Token = "" }, id));
        Assert.Equal(5, Classify(command, preview with { SavedRevision = " " }, id));
        Assert.Equal(5, Classify(command, preview with { EffectiveRevision = "" }, id));
        Assert.Equal(5, Classify(command, preview with { Differences = [null!] }, id));
    }

    /// <summary>空の差分と、候補の確認に必要な項目が欠けた応答を区別します。</summary>
    [Theory]
    [InlineData("targetId")]
    [InlineData("savedRevision")]
    [InlineData("effectiveRevision")]
    [InlineData("token")]
    [InlineData("differences")]
    [InlineData("truncated")]
    [InlineData("knownImpacts")]
    [InlineData("unknownImpacts")]
    public void MissingImpactFieldsRemainUnknown(string property)
    {
        JsonObject preview = JsonSerializer.SerializeToNode(InspectionSamples.Impact("demo"), ContractJson.Options)!.AsObject();
        Assert.True(preview.Remove(property));
        Assert.Equal(5, Classify("workflow impact", preview, "demo"));
    }

    /// <summary>HTTP での受付、空の応答、別の契約の成功値は照会成功を意味しません。</summary>
    [Theory]
    [InlineData("configuration impact")]
    [InlineData("workflow impact")]
    [InlineData("update schedule-status")]
    [InlineData("update schedules")]
    [InlineData("update schedule-operation")]
    [InlineData("log retention")]
    [InlineData("script analyze")]
    public void InvalidBodiesDoNotFallBackToUnrelatedSuccessMarkers(string command)
    {
        Assert.Equal(5, CliResponse.Classify(command, default, 200));
        Assert.Equal(5, Classify(command, null));
        Assert.Equal(5, Classify(command, true));
        Assert.Equal(5, Classify(command, new { outcome = "succeeded" }));
        Assert.Equal(5, Classify(command, new { saved = true, loaded = true, complete = true }));
    }

    /// <summary>ログ保持の照会は、照会先での反映待ちや保留を隠さず、取得自体は成功とします。</summary>
    [Fact]
    public void RetentionReturnsConfigurationAndOptionalLocalStatus()
    {
        LogRetentionView view = new(new(null, null), null);
        Assert.Equal(0, Classify("log retention", view));
        Assert.Equal(0, Classify("log retention", view with { Local = new(null, null, "unavailable", true) }));
        Assert.Equal(5, Classify("log retention", new { view.Configuration }));
    }

    /// <summary>構文検査の場合に限り、診断がなく型情報がない応答を成功と判定します。</summary>
    [Fact]
    public void ScriptAnalysisDistinguishesSyntaxAndTypeChecking()
    {
        ScriptAnalysis syntax = new("fingerprint", null, []);
        ScriptContract contract = new(new Dictionary<string, Contracts.Values.ValueTypeDefinition>(StringComparer.Ordinal), new("string"));
        Assert.Equal(0, Classify("script analyze", syntax with { Contract = contract }));
        Assert.Equal(5, Classify("script analyze", syntax));
        Assert.Equal(5, Classify("script analyze", syntax with { SuggestedContract = contract }));
        Assert.Equal(4, Classify("script analyze", syntax with { Diagnostics = ["invalid"] }));
        Assert.Equal(5, Classify("script analyze", syntax with { Fingerprint = "", Contract = contract }));
        JsonElement response = JsonSerializer.SerializeToElement(syntax, ContractJson.Options);
        Assert.Equal(0, CliResponse.Classify("script analyze", response, 200, body: new JsonObject { ["syntaxOnly"] = true }));
        Assert.Equal(0, CliResponse.Classify("script analyze", response, 200, body: new JsonObject { ["SyntaxOnly"] = true }));
        Assert.Equal(5, CliResponse.Classify("script analyze", response, 200, body: new JsonObject { ["syntaxOnly"] = false }));
    }

    /// <summary>契約の JSON 表現を経由して、個別予約を更新 ID で照合します。</summary>
    /// <returns>予約の終了コードです。</returns>
    private static int Status(UpdateScheduleView view)
        => Classify("update schedule-status", view, InspectionSamples.UpdateId.ToString("D"));

    /// <summary>実際の管理応答と同じ形式に変換して判定します。</summary>
    /// <returns>CLI の終了コードです。</returns>
    private static int Classify(string command, object? response, string? id = null)
        => CliResponse.Classify(command, JsonSerializer.SerializeToElement(response, ContractJson.Options), 200, id);
}
