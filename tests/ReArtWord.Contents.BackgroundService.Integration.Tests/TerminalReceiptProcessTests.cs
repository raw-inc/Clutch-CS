using System.IO.Pipes;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>起動要求の応答を受け取れなかった場合も、受付済みの処理に対する照会だけで結果を確認します。</summary>
public sealed class TerminalReceiptProcessTests
{
    /// <summary>送信直後に CLI が切断しても、指定した操作 ID で元の実行を追跡できます。</summary>
    /// <returns>実プロセスの起動数と照会結果の確認です。</returns>
    [Fact]
    public async Task DisconnectBeforeReadingAcceptanceDoesNotRepeatTheApplicationAsync()
    {
        TerminalCliEnvironment env = new();
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string id = Guid.NewGuid().ToString("D");
        string[] args = [.. env.Prefix, "exec", .. env.Rights, "--operation-id", id, .. env.Program("wait")];
        TerminalInvocation invocation = TerminalInvocation.Parse(["--url", env.Client.Address.AbsoluteUri, .. args]);
        using HttpResponseMessage response = await env.Client.SendAsync(HttpMethod.Get, "client/terminal/local", cancellationToken: timeout.Token).ConfigureAwait(true);
        response.EnsureSuccessStatusCode();
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token).ConfigureAwait(true);
        string name = "clutch-terminal-" + body.GetProperty("terminalEndpoint").GetGuid().ToString("N");
        using (NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(true);
            await TerminalPackets.WriteAsync(pipe, invocation.Command, TerminalPackets.RequestLimit, timeout.Token).ConfigureAwait(true);

            // 起動は完了していますが、応答を読み取る前に手元の接続を失う状況です。
            await CorePeer.WaitAsync(_ => Task.FromResult(Directory.GetFiles(env.Working, "*.started").Length == 1), timeout.Token).ConfigureAwait(true);
        }
        string[] status = [.. env.Scope, "status", "--operation-id", id];
        JsonElement pending = await env.JsonAsync(5, status, timeout.Token).ConfigureAwait(true);
        Guid request = pending.GetProperty("results")[0].GetProperty("requestId").GetGuid();
        await File.WriteAllTextAsync(Path.Combine(env.Working, "finish"), "", timeout.Token).ConfigureAwait(true);
        JsonElement final = await env.JsonAsync(0, args, timeout.Token).ConfigureAwait(true);
        Assert.Equal(request, final.GetProperty("results")[0].GetProperty("requestId").GetGuid());
        Assert.Equal("2.4.0", final.GetProperty("results")[0].GetProperty("stdout").GetString());
        Assert.Single(Directory.GetFiles(env.Working, "*.started"));
    }

    /// <summary>Core 単体でも同じ要求を二度起動せず、照会許可の取り違えを拒否します。</summary>
    /// <returns>終了後と Core 再起動後の応答、出力の保存範囲と実際の起動数です。</returns>
    [Fact]
    public async Task CoreRejectsChangedContentAndProtectsResultsAcrossRestartAsync()
    {
        TerminalCliEnvironment env = new();
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        TerminalAccess access = await env.Core.GetAsync<TerminalAccess>("terminal.access", timeout.Token).ConfigureAwait(true);
        TerminalPrincipal identity = Assert.IsType<TerminalPrincipal>(access.Select(env.Rights[1]));
        TerminalRunKey key = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        string[] program = env.Program("version");
        TerminalLaunch launch = new(key, "test", identity, new(program[1], program[2..], null, false, false, null));
        _ = await env.Core.NotifyAsync<TerminalStarted>("terminal.execute", launch, timeout.Token).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
        {
            TerminalCompletion result = await env.Core.GetAsync<TerminalCompletion>("terminal.result", key, token).ConfigureAwait(true);
            return result.Outcome is "succeeded";
        }, timeout.Token).ConfigureAwait(true);
        TerminalStarted same = await env.Core.NotifyAsync<TerminalStarted>("terminal.execute", launch, timeout.Token).ConfigureAwait(true);
        Assert.Equal("2.4.0", same.Result.Stdout);
        TerminalRunKey other = key with { Permit = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Core.GetAsync<TerminalCompletion>("terminal.result", other, timeout.Token)).ConfigureAwait(true);
        TerminalLaunch changed = launch with { Application = launch.Application with { Cwd = env.Working } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Core.NotifyAsync<TerminalStarted>("terminal.execute", changed, timeout.Token)).ConfigureAwait(true);
        await env.Core.StopAsync(timeout.Token).ConfigureAwait(true);
        await env.Core.StartAsync(timeout.Token).ConfigureAwait(true);
        TerminalStarted restored = await env.Core.NotifyAsync<TerminalStarted>("terminal.execute", launch, timeout.Token).ConfigureAwait(true);
        Assert.Equal("succeeded", restored.Result.Outcome);
        Assert.Equal(0, restored.Result.ProcessExitCode);
        Assert.Null(restored.Result.Stdout);
        Assert.True(restored.Result.Truncated);
        Assert.Single(Directory.GetFiles(env.Working, "*.started"));
    }
}
