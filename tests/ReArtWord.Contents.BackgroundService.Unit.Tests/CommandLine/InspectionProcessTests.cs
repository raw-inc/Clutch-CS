using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Observability.Logging;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>模擬 ClientHost に接続し、管理 CLI の標準出力とプロセス終了コードを照合します。</summary>
public sealed class InspectionProcessTests
{
    /// <summary>照会では接続先の確認と指定した GET だけを送り、応答本文を加工せずに返します。</summary>
    /// <returns>予約変更の ID と更新本体の ID を区別した実行結果の検証です。</returns>
    [Theory]
    [InlineData("workflow", 0)]
    [InlineData("wrong-workflow", 5)]
    [InlineData("configuration", 0)]
    [InlineData("omitted", 4)]
    [InlineData("list", 0)]
    [InlineData("empty", 0)]
    [InlineData("malformed", 5)]
    [InlineData("missing", 5)]
    [InlineData("completed", 0)]
    [InlineData("failed", 4)]
    [InlineData("waiting", 5)]
    [InlineData("wrong-update", 5)]
    [InlineData("change", 0)]
    [InlineData("retention", 0)]
    [InlineData("accepted", 5)]
    [InlineData("http-error", 3)]
    public async Task ReadOnceAsync(string scenario, int expected)
    {
        (string[] args, string path, Guid? operation, object? content, int status) = Example(scenario);
        string json = JsonSerializer.Serialize(content, ContractJson.Options);
        ConcurrentQueue<string> requests = new();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        app.MapGet("/client/network", () =>
        {
            requests.Enqueue("GET /client/network");
            return Results.Ok(new { interfaces = Array.Empty<object>(), listening = true });
        });

        app.Map("/{**path}", (HttpContext context) =>
        {
            requests.Enqueue(context.Request.Method + " " + context.Request.Path.ToUriComponent());
            return Results.Text(json, "application/json", statusCode: status);
        });

        await app.StartAsync().ConfigureAwait(true);
        (int code, string output, string error) = await ManagementCliProcess.RunAsync(app.Urls.Single(), ["--cluster", "studio", "--peer", "render", .. args]).ConfigureAwait(true);
        Assert.False(string.IsNullOrWhiteSpace(output), error);
        Assert.Equal(["GET /client/network", "GET " + path], requests.ToArray());
        using JsonDocument document = JsonDocument.Parse(output);
        JsonElement envelope = document.RootElement;
        Assert.Equal(expected, code);
        Assert.Equal(code, envelope.GetProperty("exitCode").GetInt32());
        Assert.Equal(status, envelope.GetProperty("httpStatus").GetInt32());
        Assert.Equal(operation, envelope.GetProperty("operationId").Deserialize<Guid?>());
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("requestId").ValueKind);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(json), envelope.GetProperty("response")));
    }

    /// <summary>送信先と応答を別々に指定し、別の対象が返る場合も再現します。</summary>
    /// <returns>CLI の引数、期待するパスと操作 ID、模擬応答です。</returns>
    private static (string[] Args, string Path, Guid? Operation, object? Content, int Status) Example(string scenario)
    {
        Guid id = InspectionSamples.UpdateId;
        Guid change = InspectionSamples.ChangeId;
        string list = "/api/updates/schedules";
        string[] status = ["update", "schedule-status", "--id", id.ToString("N")];
        UpdateScheduleView waiting = InspectionSamples.View(EUpdateScheduleState.Waiting, EOutcome.NotExecuted);
        return scenario switch
        {
            "workflow" => (["workflow", "impact", "--id", "one #?"], "/api/workflows/one%20%23%3F/impact", null, InspectionSamples.Impact("one #?"), 200),
            "wrong-workflow" => (["workflow", "impact", "--id", "sample"], "/api/workflows/sample/impact", null, InspectionSamples.Impact("Sample"), 200),
            "configuration" => (["configuration", "impact"], "/api/configuration/impact", null, InspectionSamples.Impact("cluster-operational"), 200),
            "omitted" => (["configuration", "impact"], "/api/configuration/impact", null, InspectionSamples.Impact("cluster-operational") with { Truncated = true }, 200),
            "list" => (["update", "schedules"], list, null, new[] { InspectionSamples.View() }, 200),
            "empty" => (["update", "schedules"], list, null, Array.Empty<UpdateScheduleView>(), 200),
            "malformed" => (["update", "schedules"], list, null, new { outcome = "succeeded" }, 200),
            "missing" => (status, list + "/" + id, id, null, 200),
            "completed" => (status, list + "/" + id, id, InspectionSamples.View(), 200),
            "failed" => (status, list + "/" + id, id, InspectionSamples.View(outcome: EOutcome.Failed), 200),
            "waiting" => (status, list + "/" + id, id, waiting, 200),
            "wrong-update" => (["update", "schedule-status", "--id", change.ToString("D")], list + "/" + change, change, InspectionSamples.View(), 200),
            "change" => (["update", "schedule-operation", "--id", change.ToString("D")], list + "/operations/" + change, change, new UpdateScheduleResult(EOutcome.Succeeded, waiting), 200),
            "retention" => (["log", "retention"], "/api/logs/retention", null, new LogRetentionView(new(null, null), null), 200),
            "accepted" => (status, list + "/" + id, id, InspectionSamples.View(), 202),
            "http-error" => (status, list + "/" + id, id, new { operationId = change, reason = "not found" }, 404),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
    }
}
