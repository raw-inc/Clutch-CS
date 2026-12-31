using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>同じ ClientHost を使う二つの実行ファイルの間で、端末と受付記録が分かれないことを確認します。</summary>
public sealed class TerminalCrossEntryTests
{
    /// <summary>片方で開いたシェルをもう片方から切り離し、元のセッションに接続して終了します。</summary>
    /// <returns>接続の解除ではシェルが終了せず、再接続後に同じシェルの終了コードが届くことの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedShellSurvivesSwitchingExecutablesAsync(bool openFromHost)
    {
        TerminalCliEnvironment env = new(viaClientHost: true);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string[] target = ["--peer", env.Cluster + "/terminal"];
        JsonElement catalog = await JsonAsync(env, openFromHost, ["shells", .. target], timeout.Token).ConfigureAwait(true);
        TerminalShell[] shells = catalog.GetProperty("shells").Deserialize<TerminalShell[]>(ContractJson.Options)!;
        string shell = TerminalTestRequest.RequireShell(shells, TerminalTestRequest.CommandShell);
        Task<(int Code, string Output, string Error)> opened = InvokeAsync(env, openFromHost, ["open", .. target, .. env.Rights, "--shell", shell], "", timeout.Token);
        try
        {
            await CorePeer.WaitAsync(async token =>
            {
                if (opened.IsCompleted)
                {
                    throw new InvalidOperationException((await opened.ConfigureAwait(true)).Error);
                }
                TerminalSessionState[] states = await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", token).ConfigureAwait(true);
                return states.Length == 1 && states[0].ConnectionId.HasValue;
            }, timeout.Token).ConfigureAwait(true);
            JsonElement list = await JsonAsync(env, !openFromHost, ["list", .. target], timeout.Token).ConfigureAwait(true);
            JsonElement session = Assert.Single(list.GetProperty("peers")[0].GetProperty("sessions").EnumerateArray());
            Assert.True(session.GetProperty("connected").GetBoolean());
            Assert.Equal(shell, session.GetProperty("application").GetString());
            DateTimeOffset started = session.GetProperty("startedAt").GetDateTimeOffset();
            string id = session.GetProperty("sessionId").GetString()!;
            string[] existing = [.. target, "--session-id", id];
            _ = await JsonAsync(env, !openFromHost, ["detach", .. existing], timeout.Token).ConfigureAwait(true);
            Assert.Equal(5, (await opened.ConfigureAwait(true)).Code);
            TerminalSessionState detached = Assert.Single(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));
            Assert.Equal(Guid.Parse(id), detached.Session.SessionId);
            Assert.Equal(started, detached.Session.StartedAt);
            Assert.False(detached.Session.Exited);
            Assert.Null(detached.ConnectionId);
            (int code, string output, string error) = await InvokeAsync(env, !openFromHost, ["attach", .. existing, .. env.Rights],
                "echo shell-continued\rexit 7\r", timeout.Token).ConfigureAwait(true);
            Assert.True(code == 4, error + output);
            Assert.Contains("shell-continued", output, StringComparison.Ordinal);
            Assert.Contains("processExitCode=7", error, StringComparison.Ordinal);
            TerminalSessionState finished = Assert.Single(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));
            Assert.Equal(detached.Session.SessionId, finished.Session.SessionId);
            Assert.Equal(detached.Session.StartedAt, finished.Session.StartedAt);
            Assert.Equal(7, finished.ProcessExitCode);
        }
        finally
        {
            if (!opened.IsCompleted)
            {
                await timeout.CancelAsync().ConfigureAwait(true);
                await ((Task)opened).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }
    }

    /// <summary>同名のシェルを短い名前で指定した場合も、利用できない権限を指定した場合も、端末を作成しません。</summary>
    /// <returns>入力の曖昧さと権限不足を区別した終了コード、及びセッション一覧の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedShellSelectionLeavesNoSessionAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));

        // OS の PATH や /etc/shells に重複がなくても、試験用 Core だけに同名の候補を見せます。
        string standard = TerminalTestRequest.CommandShell;
        string other = Path.Combine(env.Working, Path.GetFileName(standard));
        if (OperatingSystem.IsWindows())
        {
            File.Copy(standard, other);
        }
        else
        {
            File.CreateSymbolicLink(other, standard);
        }
        env.Core.StartEnvironment["PATH"] = env.Working + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        TerminalShell[] shells = await env.Core.GetAsync<TerminalShell[]>("terminal.shells", timeout.Token).ConfigureAwait(true);
        string shell = TerminalTestRequest.RequireShell(shells, standard);
        _ = TerminalTestRequest.RequireShell(shells, other);
        (int ambiguous, _, string error) = await env.RunAsync([.. env.Prefix, "open", .. env.Rights, "--shell", Path.GetFileNameWithoutExtension(shell)],
            "exit 7\r", timeout.Token).ConfigureAwait(true);
        Assert.Equal(2, ambiguous);
        Assert.Contains("absolute path", error, StringComparison.Ordinal);
        Assert.Empty(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));

        TerminalAccess access = await env.Core.GetAsync<TerminalAccess>("terminal.access", timeout.Token).ConfigureAwait(true);
        string system = "system";
        string unavailable = access.Select(system) is null ? system
                                                           : "admin";
        (int denied, _, _) = await env.RunAsync([.. env.Prefix, "open", "--privilege", unavailable, "--shell", shell],
            "exit 7\r", timeout.Token).ConfigureAwait(true);
        Assert.Equal(4, denied);
        Assert.Empty(await env.Core.GetAsync<TerminalSessionState[]>("terminal.sessions", timeout.Token).ConfigureAwait(true));
    }

    /// <summary>片方が作った計画をもう片方で開始し、双方で同じ操作 ID を指定してもピアごとに一回だけ実行します。</summary>
    /// <returns>操作 ID、要求 ID、実行回数と最終出力の検証です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanAndResultsBelongToTheResidentHostAsync(bool previewFromHost)
    {
        TerminalCliEnvironment env = new(viaClientHost: true);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(two: true, cancellationToken: timeout.Token).ConfigureAwait(true);
        string[] scope = ["--cluster", env.Cluster];
        JsonElement plan = await JsonAsync(env, previewFromHost, ["preview", .. scope, "--all-peers", "--expect-count", "2",
            .. env.Rights, .. env.Program("version")], timeout.Token).ConfigureAwait(true);
        Assert.Empty(Directory.GetFiles(env.Working, "*.started"));
        string id = Guid.NewGuid().ToString("D");
        string[] start = ["start", .. scope, "--plan-id", plan.GetProperty("planId").GetString()!, "--operation-id", id];
        JsonElement first = await JsonAsync(env, !previewFromHost, [.. start, "-d"], timeout.Token).ConfigureAwait(true);
        Assert.True(first.GetProperty("accepted").GetBoolean());
        JsonElement[] reports = await Task.WhenAll(JsonAsync(env, false, start, timeout.Token), JsonAsync(env, true, start, timeout.Token)).ConfigureAwait(true);
        JsonElement status = await JsonAsync(env, previewFromHost, ["status", .. scope, "--operation-id", id], timeout.Token).ConfigureAwait(true);
        Guid[] requests = RequestIds(first);
        Assert.Equal(2, requests.Distinct().Count());
        foreach (JsonElement report in reports.Append(status))
        {
            Assert.Equal(id, report.GetProperty("operationId").GetString());
            Assert.Equal(requests, RequestIds(report));
            Assert.All(report.GetProperty("results").EnumerateArray(), row => Assert.Equal("2.4.0", row.GetProperty("stdout").GetString()));
        }
        Assert.Equal(2, Directory.GetFiles(env.Working, "*.started").Length);
    }

    /// <summary>ピアごとに固定された要求 ID を取り出します。</summary>
    /// <returns>受付順の要求 ID です。</returns>
    private static Guid[] RequestIds(JsonElement report)
        => report.GetProperty("results").EnumerateArray().Select(row => row.GetProperty("requestId").GetGuid()).ToArray();

    /// <summary>呼び出し元が変わっても同じ形式で結果を受け取ります。</summary>
    /// <returns>成功した操作の JSON です。</returns>
    private static async Task<JsonElement> JsonAsync(TerminalCliEnvironment env, bool fromHost, string[] args, CancellationToken cancellationToken = default)
    {
        (int code, string output, string error) = await InvokeAsync(env, fromHost, ["--json", .. args], "", cancellationToken).ConfigureAwait(true);
        Assert.True(code == 0, error + output);
        return JsonSerializer.Deserialize<JsonElement>(output);
    }

    /// <summary>同じ URL と引数列を、それぞれの実行ファイルに渡します。</summary>
    /// <returns>実際の標準入出力と終了コードです。</returns>
    private static Task<(int Code, string Output, string Error)> InvokeAsync(TerminalCliEnvironment env, bool fromHost, string[] args, string input, CancellationToken cancellationToken = default)
    {
        if (fromHost)
        {
            return env.RunAsync(args, input, cancellationToken);
        }
        return ManagementCliProcess.RunWithInputAsync(env.Client.Address.AbsoluteUri, ["terminal", .. args], input, cancellationToken);
    }
}
