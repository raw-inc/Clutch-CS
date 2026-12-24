using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ReArtWord.Contents.BackgroundService.CommandLine;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>管理 CLI の引数から HTTP 要求と出力まで、照会する ID の用途を確認します。</summary>
public sealed class CommandIdentifierTests
{
    private const string LookupId = "44444444-4444-4444-8444-444444444444";

    /// <summary>GUID に見えるワークフロー名も操作 ID にはせず、予約と予約変更は別々に照会します。</summary>
    /// <returns>接続先の確認と指定された 1 件だけの読み取りです。</returns>
    [Theory]
    [InlineData("workflow impact", "demo-42", "/api/workflows/demo-42/impact", false)]
    [InlineData("workflow impact", "one #?", "/api/workflows/one%20%23%3F/impact", false)]
    [InlineData("workflow impact", "11111111-1111-4111-8111-111111111111", "/api/workflows/11111111-1111-4111-8111-111111111111/impact", false)]
    [InlineData("workflow get", "demo-42", "/api/workflows/demo-42", false)]
    [InlineData("workflow detached-detail", "demo-42", "/api/workflows/demo-42/detached", false)]
    [InlineData("update schedule-status", "11111111111141118111111111111111", "/api/updates/schedules/11111111-1111-4111-8111-111111111111", true)]
    [InlineData("update schedule-operation", "22222222-2222-4222-8222-222222222222", "/api/updates/schedules/operations/22222222-2222-4222-8222-222222222222", true)]
    [InlineData("run-status", "33333333-3333-4333-8333-333333333333", "/api/runs/33333333-3333-4333-8333-333333333333", true)]
    [InlineData("conflict status", LookupId, "/api/conflicts/operations/" + LookupId, true)]
    [InlineData("configuration status", LookupId, "/api/configuration/operations/" + LookupId, true)]
    [InlineData("trace status", LookupId, "/api/trace/operations/" + LookupId, true)]
    [InlineData("workflow detached-status", LookupId, "/api/workflows/detached/operations/" + LookupId, true)]
    [InlineData("workflow run-status", LookupId, "/api/runs/" + LookupId, true)]
    [InlineData("workflow operation", LookupId, "/api/workflows/operations/" + LookupId, true)]
    [InlineData("workflow cancel-status", LookupId, "/api/runs/cancellations/" + LookupId, true)]
    [InlineData("operation status", LookupId, "/api/operations/" + LookupId, true)]
    [InlineData("snapshot capture-status", LookupId, "/api/snapshots/captures/" + LookupId, true)]
    [InlineData("snapshot restore-status", LookupId, "/api/snapshots/restores/" + LookupId, true)]
    [InlineData("file operation", LookupId, "/api/files/operations/" + LookupId, true)]
    [InlineData("safety status", LookupId, "/api/safety/operations/" + LookupId, true)]
    [InlineData("update status", LookupId, "/api/updates/" + LookupId, true)]
    public async Task LookupUsesOnlyTheRequestedIdentifierAsync(string command, string id, string path, bool operation)
    {
        ArgumentNullException.ThrowIfNull(command);
        ConcurrentQueue<string> requests = new();
        WebApplication app = Create(requests);
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        await app.StartAsync().ConfigureAwait(true);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int code = await CommandLineApplication.RunAsync(["--url", app.Urls.Single(), "--cluster", "studio", "--peer", "render", .. command.Split(' '), "--id", id],
            TextReader.Null, output, error).ConfigureAwait(true);
        Assert.Equal(["/client/network", path], requests);
        Assert.Equal(3, code);
        JsonElement result = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(404, result.GetProperty("httpStatus").GetInt32());
        if (operation)
        {
            Assert.Equal(Guid.Parse(id), result.GetProperty("operationId").GetGuid());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("operationId").ValueKind);
            Assert.Empty(error.ToString());
        }
    }

    /// <summary>不正な ID や不要な ID は、接続確認を送る前に拒否します。</summary>
    /// <returns>入力エラーと HTTP 要求が 0 件であることの確認です。</returns>
    [Theory]
    [InlineData("workflow impact", " ")]
    [InlineData("workflow impact", ".")]
    [InlineData("workflow impact", "..")]
    [InlineData("workflow impact", "a/b")]
    [InlineData("workflow impact", @"a\b")]
    [InlineData("update schedule-status", "demo-42")]
    [InlineData("update schedule-operation", "demo-42")]
    [InlineData("update schedule-status", "00000000-0000-0000-0000-000000000000")]
    [InlineData("update schedule-operation", "00000000-0000-0000-0000-000000000000")]
    public async Task InvalidMissingOrRepeatedIdIsLocalAsync(string command, string invalid)
    {
        ArgumentNullException.ThrowIfNull(command);
        ConcurrentQueue<string> requests = new();
        WebApplication app = Create(requests);
        await using ConfiguredAsyncDisposable lifetime = app.ConfigureAwait(true);
        await app.StartAsync().ConfigureAwait(true);
        string[] target = ["--url", app.Urls.Single(), "--cluster", "studio", "--peer", "render"];
        string[] lookup = [.. target, .. command.Split(' ')];
        string valid = Guid.NewGuid().ToString("D");
        string[][] cases = [lookup, [.. lookup, "--id", invalid], [.. lookup, "--id", valid, "--id", valid], [.. target, "update", "schedules", "--id", valid]];
        foreach (string[] args in cases)
        {
            Assert.Equal(2, await CommandLineApplication.RunAsync(args, TextReader.Null, TextWriter.Null, TextWriter.Null).ConfigureAwait(true));
        }
        Assert.Empty(requests);
    }

    /// <summary>応答の業務判定とは独立して、存在しない ID も正しい照会先へ届くことを確認します。</summary>
    /// <returns>受け取ったパスと対象を検査し、照会先では 404 を返すローカルサーバーです。</returns>
    private static WebApplication Create(ConcurrentQueue<string> requests)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        app.MapGet("/client/network", () =>
        {
            requests.Enqueue("/client/network");
            return Results.Ok(new { interfaces = Array.Empty<object>(), listening = true });
        });

        app.MapGet("/{**path}", (HttpContext context) =>
        {
            Assert.Equal("studio", context.Request.Headers["X-Contents-Cluster"].ToString());
            Assert.Equal("render", context.Request.Headers["X-Contents-Peer"].ToString());
            requests.Enqueue(context.Request.Path.ToUriComponent() + context.Request.QueryString);
            return Results.NotFound(new { reason = "not found" });
        });

        return app;
    }
}
