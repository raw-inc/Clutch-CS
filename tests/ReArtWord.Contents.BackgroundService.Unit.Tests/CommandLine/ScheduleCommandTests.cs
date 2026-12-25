using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ReArtWord.Contents.BackgroundService.CommandLine;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>結果が届かない場合も予約変更を再送せず、照会の中断と区別します。</summary>
public sealed class ScheduleCommandTests
{
    /// <summary>保存と取消の要求で変更 ID を固定し、予約の更新 ID を書き換えません。</summary>
    /// <returns>送信したヘッダー・本文と、受信した変更結果の確認です。</returns>
    [Theory]
    [InlineData("save", EUpdateScheduleState.Waiting)]
    [InlineData("cancel", EUpdateScheduleState.Cancelled)]
    public async Task ChangesKeepBothIdentifiersAsync(string action, EUpdateScheduleState state)
    {
        WebApplication app = Create();
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        ConcurrentQueue<(string Header, JsonElement Body)> sent = new();
        UpdateScheduleView view = InspectionSamples.View(state, EOutcome.NotExecuted);
        UpdateScheduleResult result = new(EOutcome.Succeeded, view);
        app.MapPost("/api/updates/schedules/" + action, async (HttpContext context) =>
        {
            JsonElement body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(true);
            sent.Enqueue((context.Request.Headers["X-Contents-Request"].ToString(), body));
            return Results.Json(result, ContractJson.Options);
        });

        await app.StartAsync().ConfigureAwait(true);
        object request = action switch
        {
            "save" => new UpdateScheduleRequest(InspectionSamples.ChangeId, view.Schedule.Plan),
            "cancel" => new UpdateScheduleCancelRequest(InspectionSamples.ChangeId, InspectionSamples.UpdateId, "previous"),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        string id = InspectionSamples.ChangeId.ToString("D");
        using StringReader input = new(JsonSerializer.Serialize(request, ContractJson.Options));
        using StringWriter output = new(CultureInfo.InvariantCulture);
        int code = await CommandLineApplication.RunAsync([.. Target(app), "schedule-" + action, "--body", "-", "--operation-id", id], input, output, TextWriter.Null).ConfigureAwait(true);
        Assert.Equal(0, code);
        (string header, JsonElement content) = Assert.Single(sent);
        Assert.Equal(id, header);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(request, ContractJson.Options), content));
        JsonElement report = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(code, report.GetProperty("exitCode").GetInt32());
        Assert.Equal(id, report.GetProperty("operationId").GetString());
        Assert.Equal(id, report.GetProperty("requestId").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(result, ContractJson.Options), report.GetProperty("response")));
    }

    /// <summary>受信途中の切断と利用者による取消を、要求が届いた後に発生させます。</summary>
    /// <returns>読取時の接続不能・取消と、変更後の結果不明の確認です。</returns>
    [Theory]
    [InlineData(false, false, 6)]
    [InlineData(false, true, 130)]
    [InlineData(true, false, 5)]
    [InlineData(true, true, 5)]
    public async Task InterruptionAfterSendDoesNotReplayAsync(bool mutation, bool cancel, int expected)
    {
        using CancellationTokenSource stop = new();
        WebApplication app = Create();
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        ConcurrentQueue<string> sent = new();
        app.Map("/api/{**path}", async (HttpContext context) =>
        {
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted).ConfigureAwait(true);
            sent.Enqueue(context.Request.Method);
            if (cancel)
            {
                await stop.CancelAsync().ConfigureAwait(true);
                return;
            }

            // HTTP の応答を開始してから接続を閉じ、接続先の検証や送信前の失敗とは区別します。
            context.Response.ContentLength = 100;
            await context.Response.WriteAsync("{", context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(true);
            context.Abort();
        });

        await app.StartAsync().ConfigureAwait(true);
        string[] args = mutation ? ["schedule-cancel", "--body", "-"]
                                 : ["schedules"];
        using StringReader input = new(JsonSerializer.Serialize(new UpdateScheduleCancelRequest(InspectionSamples.ChangeId, InspectionSamples.UpdateId, "previous"), ContractJson.Options));
        int code = await CommandLineApplication.RunAsync([.. Target(app), .. args], input, TextWriter.Null, TextWriter.Null, stop.Token).ConfigureAwait(true);
        string method = mutation ? "POST"
                                 : "GET";
        Assert.Equal(method, Assert.Single(sent));
        Assert.Equal(expected, code);
    }

    /// <summary>本文が空、または JSON を読めない場合でも、空配列による成功と混同しません。</summary>
    /// <returns>標準出力の JSON と終了コードの確認です。</returns>
    [Theory]
    [InlineData("")]
    [InlineData("[")]
    [InlineData("not json")]
    public async Task MissingJsonIsNotAnEmptyListAsync(string text)
    {
        WebApplication app = Create();
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        app.MapGet("/api/updates/schedules", () => Results.Text(text));
        await app.StartAsync().ConfigureAwait(true);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        Assert.Equal(5, await CommandLineApplication.RunAsync([.. Target(app), "schedules"], TextReader.Null, output, TextWriter.Null).ConfigureAwait(true));
        JsonElement report = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(5, report.GetProperty("exitCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("response").ValueKind);
    }

    /// <summary>実行中の模擬 ClientHost だけを接続先にします。</summary>
    /// <returns>更新コマンドの共通引数です。</returns>
    private static string[] Target(WebApplication app)
        => ["--url", app.Urls.Single(), "--cluster", "studio", "--peer", "render", "update"];

    /// <summary>未使用のループバックポートで CLI の接続確認に応答します。</summary>
    /// <returns>試験ごとに起動する模擬 ClientHost です。</returns>
    private static WebApplication Create()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        app.MapGet("/client/network", () => Results.Ok(new { interfaces = Array.Empty<object>(), listening = true }));
        return app;
    }
}
