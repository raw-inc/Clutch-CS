using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>Web と管理 CLI が同じ実体と入力の連番を共有することを確認します。</summary>
public sealed class TerminalCliOwnershipTests
{
    /// <summary>Web で作った端末の引継ぎ、他の CLI からの接続解除、Web への返却を検証します。</summary>
    /// <returns>古い所有者や確認トークンでは新しい端末を操作できないことの確認です。</returns>
    [Fact]
    public async Task WebAndCliExchangeTheSameLiveSessionAsync()
    {
        TerminalCliEnvironment env = new();
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        TerminalRequest request = await TerminalTestRequest.CreateAsync(env.Core, cancellationToken: timeout.Token).ConfigureAwait(true);
        using HttpResponseMessage created = await env.Client.SendAsync(HttpMethod.Post, "api/terminal/create", request, env.Cluster, "terminal", Guid.NewGuid(), timeout.Token).ConfigureAwait(true);
        created.EnsureSuccessStatusCode();
        TerminalView original = (await created.Content.ReadFromJsonAsync<TerminalView>(ContractJson.Options, timeout.Token).ConfigureAwait(true))!;
        string id = original.SessionId.ToString("D");
        string[] attach = [.. env.Prefix, "attach", "--session-id", id, .. env.Rights];
        string[] close = [.. env.Prefix, "close", "--session-id", id, .. env.Rights];
        string[] detach = [.. env.Prefix, "detach", "--session-id", id];
        string url = env.Client.Address.AbsoluteUri;
        JsonElement targets = await env.JsonAsync(0, [.. env.Prefix, "targets"], timeout.Token).ConfigureAwait(true);
        Guid instance = targets.GetProperty("targets")[0].GetProperty("instanceId").GetGuid();
        using ClientWebSocket web = await TerminalStreamProcessTests.ConnectAsync(env.Client.Address, env.Cluster, instance, request, timeout.Token).ConfigureAwait(true);
        _ = await TerminalStreamProcessTests.UntilReadyAsync(web, timeout.Token).ConfigureAwait(true);
        string stale = await ConfirmAsync(url, ["--json", .. close], timeout.Token).ConfigureAwait(true);
        string confirm = await ConfirmAsync(url, attach, timeout.Token).ConfigureAwait(true);
        TerminalSessionState unchanged = Assert.Single(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));
        Assert.Equal(request.Owner, unchanged.Session.Owner);
        Assert.NotNull(unchanged.ConnectionId);
        Task<(int Code, string Output, string Error)> first = ManagementCliProcess.RunWithInputAsync(url, [.. attach, "--confirm", confirm], "", timeout.Token);
        try
        {
            await WaitForConnectionAsync(env, request.Owner, timeout.Token).ConfigureAwait(true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Core.NotifyAsync<TerminalView>("terminal.input", request with { Data = "QQ==" }, timeout.Token)).ConfigureAwait(true);
            _ = await env.JsonAsync(4, [.. close, "--confirm", stale], timeout.Token).ConfigureAwait(true);
            _ = await env.JsonAsync(0, detach, timeout.Token).ConfigureAwait(true);
            Assert.Equal(5, (await first.ConfigureAwait(true)).Code);
        }
        finally
        {
            if (!first.IsCompleted)
            {
                await timeout.CancelAsync().ConfigureAwait(true);
                await ((Task)first).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }
        TerminalSessionState detached = Assert.Single(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));
        Assert.False(detached.Session.Exited);
        Assert.Null(detached.ConnectionId);
        Assert.Equal(original.StartedAt, detached.Session.StartedAt);
        TerminalRequest takeover = request with { Owner = Guid.NewGuid() };
        Task<(int Code, string Output, string Error)> second = ManagementCliProcess.RunWithInputAsync(url, attach, "", timeout.Token);
        try
        {
            await WaitForConnectionAsync(env, detached.Session.Owner, timeout.Token).ConfigureAwait(true);
            using HttpResponseMessage claimed = await env.Client.SendAsync(HttpMethod.Post, "api/terminal/claim", takeover, env.Cluster, "terminal", Guid.NewGuid(), timeout.Token).ConfigureAwait(true);
            claimed.EnsureSuccessStatusCode();
            Assert.Equal(5, (await second.ConfigureAwait(true)).Code);
        }
        finally
        {
            if (!second.IsCompleted)
            {
                await timeout.CancelAsync().ConfigureAwait(true);
                await ((Task)second).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }
        using ClientWebSocket returned = await TerminalStreamProcessTests.ConnectAsync(env.Client.Address, env.Cluster, instance, takeover, timeout.Token).ConfigureAwait(true);
        _ = await TerminalStreamProcessTests.UntilReadyAsync(returned, timeout.Token).ConfigureAwait(true);
        _ = await env.JsonAsync(4, detach, timeout.Token).ConfigureAwait(true);
        string current = await ConfirmAsync(url, ["--json", .. close], timeout.Token).ConfigureAwait(true);
        Assert.NotEqual(stale, current);
        _ = await env.JsonAsync(0, [.. close, "--confirm", current], timeout.Token).ConfigureAwait(true);
        Assert.Empty(await env.Core.GetAsync<TerminalView[]>("terminal.list", timeout.Token).ConfigureAwait(true));
    }

    /// <summary>入力元を切断しても受付済みのプロセスを再起動せず、別の ClientHost 実体から元の結果を確認します。</summary>
    /// <returns>受付直後の切断・再起動・同一 ID の再照会の検証です。</returns>
    [Fact]
    public async Task DetachedExecutionSurvivesClientRestartAsync()
    {
        TerminalCliEnvironment env = new();
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string id = Guid.NewGuid().ToString("D");
        string[] command = [.. env.Prefix, "exec", .. env.Rights, "--operation-id", id];
        string[] args = [.. command, "-d", .. env.Program("wait")];
        string[] status = [.. env.Scope, "status", "--operation-id", id];
        JsonElement accepted = await env.JsonAsync(0, args, timeout.Token).ConfigureAwait(true);
        Assert.True(accepted.GetProperty("accepted").GetBoolean());
        string? request = accepted.GetProperty("results")[0].GetProperty("requestId").GetString();
        await CorePeer.WaitAsync(_ => Task.FromResult(Directory.GetFiles(env.Working, "*.started").Length == 1), timeout.Token).ConfigureAwait(true);
        _ = await env.JsonAsync(5, status, timeout.Token).ConfigureAwait(true);
        await env.Client.StopAsync(timeout.Token).ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(env.Working, "finish"), string.Empty, timeout.Token).ConfigureAwait(true);
        await env.Client.StartAsync(timeout.Token).ConfigureAwait(true);
        await env.WaitAsync(timeout.Token).ConfigureAwait(true);
        JsonElement final = await env.JsonAsync(0, status, timeout.Token).ConfigureAwait(true);
        Assert.Equal("2.4.0", final.GetProperty("results")[0].GetProperty("stdout").GetString());
        Assert.Equal(request, final.GetProperty("results")[0].GetProperty("requestId").GetString());
        _ = await env.JsonAsync(0, args, timeout.Token).ConfigureAwait(true);
        _ = await env.JsonAsync(2, [.. command, .. env.Program("version")], timeout.Token).ConfigureAwait(true);
        Assert.Single(Directory.GetFiles(env.Working, "*.started"));
    }

    /// <summary>確認後に Core が交代した場合は、名前が同じでも新しい実体へ実行しません。</summary>
    /// <returns>開始前の全件再照合と、処理済み ID を使った再実行防止の確認です。</returns>
    [Fact]
    public async Task ReplacementNeverReceivesAPlannedOrRepeatedLaunchAsync()
    {
        TerminalCliEnvironment env = new();
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(two: true, cancellationToken: timeout.Token).ConfigureAwait(true);
        string[] preview = [.. env.Scope, "preview", "--all-peers", .. env.Rights, .. env.Program("version")];
        JsonElement plan = await env.JsonAsync(0, preview, timeout.Token).ConfigureAwait(true);
        string operation = Guid.NewGuid().ToString("D");
        string[] direct = [.. env.Prefix, "exec", "--operation-id", operation, .. env.Rights, .. env.Program("version")];
        _ = await env.JsonAsync(0, direct, timeout.Token).ConfigureAwait(true);
        await env.Core.StopAsync(timeout.Token).ConfigureAwait(true);
        await env.Core.StartAsync(timeout.Token).ConfigureAwait(true);
        await env.WaitAsync(timeout.Token).ConfigureAwait(true);
        string planId = plan.GetProperty("planId").GetString()!;
        JsonElement refused = await env.JsonAsync(4, [.. env.Scope, "start", "--plan-id", planId], timeout.Token).ConfigureAwait(true);
        Assert.Equal("notStarted", refused.GetProperty("outcome").GetString());
        JsonElement completed = await env.JsonAsync(0, direct, timeout.Token).ConfigureAwait(true);
        JsonElement result = completed.GetProperty("results")[0];
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("stdout").ValueKind);
        Assert.Single(Directory.GetFiles(env.Working, "*.started"));
    }

    /// <summary>接続先とセッションが表示された後にだけ確認します。</summary>
    /// <returns>表示された対象に限定した確認用の値です。</returns>
    private static async Task<string> ConfirmAsync(string address, string[] args, CancellationToken cancellationToken = default)
    {
        (int code, string output, string error) = await ManagementCliProcess.RunWithInputAsync(address, args, "", cancellationToken).ConfigureAwait(true);
        Assert.Equal(4, code);
        JsonElement reply = JsonSerializer.Deserialize<JsonElement>(output);
        Assert.True(reply.GetProperty("session").TryGetProperty("application", out _));
        string token = reply.GetProperty("confirmation").GetString()!;
        Assert.Contains("--confirm " + token, error, StringComparison.Ordinal);
        return token;
    }

    /// <summary>チケット発行と実接続を区別します。</summary>
    /// <returns>Core が入力元の接続を確認するまでの待機です。</returns>
    private static Task WaitForConnectionAsync(TerminalCliEnvironment env, Guid previous, CancellationToken cancellationToken = default)
        => CorePeer.WaitAsync(async token => (await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", token).ConfigureAwait(true))
            .Any(item => item.Session.Owner != previous && item.ConnectionId.HasValue), cancellationToken);
}
