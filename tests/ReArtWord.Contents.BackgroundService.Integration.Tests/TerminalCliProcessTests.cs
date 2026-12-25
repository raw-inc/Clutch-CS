using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>管理 CLI の実行から ClientHost・Core・子プロセスの終了までを確認します。</summary>
public sealed class TerminalCliProcessTests
{
    /// <summary>実行可能なモードでは子の権限まで確認し、それ以外は起動拒否を確認します。</summary>
    /// <returns>実行回数と実際のトークンの照合です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitPrivilegeMustMatchTheActualProcessAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        JsonElement access = await env.JsonAsync(0, [.. env.Prefix, "capabilities"], timeout.Token).ConfigureAwait(true);
        JsonElement modes = access.GetProperty("modes");
        Assert.Equal(modes.GetProperty("userAvailable").GetBoolean(), access.GetProperty("user").ValueKind == JsonValueKind.Object);
        Assert.Equal(modes.GetProperty("administratorAvailable").GetBoolean(), access.GetProperty("administrator").ValueKind == JsonValueKind.Object);
        int starts = 0;
        foreach (string mode in new[] { "user", "admin", "system" })
        {
            string field = mode switch { "user" => "user", _ => "administrator" };
            JsonElement identity = access.GetProperty(field);
            bool available = identity.ValueKind == JsonValueKind.Object && string.Equals(identity.GetProperty("privilege").GetString(), mode, StringComparison.Ordinal);
            string[] args = [.. env.Prefix, "exec", "--privilege", mode, .. env.Program("identity")];
            if (!available)
            {
                JsonElement denied = await env.JsonAsync(4, args, timeout.Token).ConfigureAwait(true);
                Assert.False(string.IsNullOrWhiteSpace(denied.GetProperty("reason").GetString()));
                Assert.Equal(starts, Directory.GetFiles(env.Working, "*.started").Length);
                continue;
            }
            JsonElement report = await env.JsonAsync(0, args, timeout.Token).ConfigureAwait(true);
            starts++;
            JsonElement child = JsonSerializer.Deserialize<JsonElement>(report.GetProperty("results")[0].GetProperty("stdout").GetString()!);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(identity.GetProperty("identity").GetString(), child.GetProperty("sid").GetString());
                Assert.Equal(mode is "admin" or "system", child.GetProperty("admin").GetBoolean());
                Assert.Equal(mode is "system", child.GetProperty("system").GetBoolean());
            }
            else
            {
                Assert.Equal(identity.GetProperty("user").GetString(), child.GetProperty("user").GetString());
            }
            Assert.Equal(starts, Directory.GetFiles(env.Working, "*.started").Length);
        }
        Assert.InRange(starts, 1, 2);
    }

    /// <summary>一度だけ起動したアプリに回答し、終了直前の出力と実終了コードを受け取ります。</summary>
    /// <returns>同一 ID を再照会しても起動が一回だけであることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractiveApplicationReturnsAfterLastOutputAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string id = Guid.NewGuid().ToString("D");
        string[] args = [.. env.Prefix, "exec", "-it", .. env.Rights, "--operation-id", id, "--cwd", env.Working, .. env.Program("ask")];
        (int code, string output, string error) = await env.RunAsync(args, "yes\r", timeout.Token).ConfigureAwait(true);
        Assert.True(code == 4, error + output);
        Assert.Contains("Save?", output, StringComparison.Ordinal);
        Assert.Contains("final=yes", output, StringComparison.Ordinal);
        Assert.Contains("processExitCode=7", error, StringComparison.Ordinal);
        Assert.Equal(env.Working, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(env.Working, "*.started")), timeout.Token).ConfigureAwait(true));
        JsonElement list = await env.JsonAsync(0, [.. env.Prefix, "list"], timeout.Token).ConfigureAwait(true);
        JsonElement session = Assert.Single(list.GetProperty("peers")[0].GetProperty("sessions").EnumerateArray());
        Assert.True(session.GetProperty("exited").GetBoolean());
        Assert.Equal(7, session.GetProperty("processExitCode").GetInt32());
        (int replay, _, _) = await env.RunAsync(args, "no\r", timeout.Token).ConfigureAwait(true);
        Assert.Equal(4, replay);
        Assert.Single(Directory.GetFiles(env.Working, "*.started"));

        // PTY と通常起動では Windows で使う API が異なるため、双方で引数境界を確認します。
        string[] vector = [.. env.Prefix, "exec", "-t", .. env.Rights, .. env.Program("vector"),
            "", "展示", "two words", "a\"b", "trailing \\", "--peer", "secret", "--stdin"];
        (int result, string data, string diagnostic) = await env.RunAsync(vector, "", timeout.Token).ConfigureAwait(true);
        Assert.True(result == 0, diagnostic + data);
        Assert.Contains("argv-ok", data, StringComparison.Ordinal);
    }

    /// <summary>既存コマンドの値、空引数、アプリのオプション、および入力終端を区別します。</summary>
    /// <returns>入力の有無と終了コード・出力の分離の検証です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectExecutionKeepsArgumentsAndEofAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string[] prefix = ["--cluster", env.Cluster, "--peer", "terminal"];
        (int status, _, _) = await ManagementCliProcess.RunAsync(env.Client.Address.AbsoluteUri, [.. prefix, "status"], timeout.Token).ConfigureAwait(true);
        Assert.Equal(0, status);
        JsonElement caps = await env.JsonAsync(0, [.. env.Prefix, "capabilities"], timeout.Token).ConfigureAwait(true);
        Assert.True(caps.GetProperty("direct").GetBoolean());
        JsonElement shells = await env.JsonAsync(0, [.. env.Prefix, "shells"], timeout.Token).ConfigureAwait(true);
        Assert.NotEmpty(shells.GetProperty("shells").EnumerateArray());
        string[] tail = ["", "two words", "展示", "a\"b", "C:\\test dir\\", "--peer", "--version", "secret", "--stdin", "private-fixture-value"];
        foreach (bool forward in new[] { false, true })
        {
            string[] input = forward ? ["-i"]
                                     : [];
            string[] args = [.. env.Prefix, "exec", .. input, .. env.Rights, "--json", .. env.Program("input"), .. tail];
            (int code, string output, string error) = await env.RunAsync(args, "fixture-input", timeout.Token).ConfigureAwait(true);
            Assert.True(code == 4, error + output);
            Assert.DoesNotContain("private-fixture-value", error, StringComparison.Ordinal);
            JsonElement report = JsonSerializer.Deserialize<JsonElement>(output);
            JsonElement result = report.GetProperty("results")[0];
            Assert.Equal(7, result.GetProperty("processExitCode").GetInt32());
            Assert.Equal("last error", result.GetProperty("stderr").GetString());
            JsonElement actual = JsonSerializer.Deserialize<JsonElement>(result.GetProperty("stdout").GetString()!);
            Assert.Equal(tail, actual.GetProperty("arguments").Deserialize<string[]>());
            string expected = forward ? "fixture-input"
                                      : "";
            Assert.Equal(expected, actual.GetProperty("text").GetString());
        }
        foreach (string folder in new[] { "client", "state" })
        {
            foreach (string file in Directory.GetFiles(Path.Combine(env.Core.DirectoryPath, folder, "terminal-operations")))
            {
                string text = await File.ReadAllTextAsync(file, timeout.Token).ConfigureAwait(true);
                Assert.DoesNotContain("private-fixture-value", text, StringComparison.Ordinal);
                Assert.DoesNotContain("fixture-input", text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>両出力が保存上限を超えてもプロセスを詰まらせず、開始不能と期限後の終了を区別します。</summary>
    /// <returns>大量出力と実行期限の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutputIsBoundedWithoutBlockingTheProcessAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string[] args = [.. env.Prefix, "exec", .. env.Rights];
        JsonElement large = await env.JsonAsync(0, [.. args, .. env.Program("flood")], timeout.Token).ConfigureAwait(true);
        JsonElement item = large.GetProperty("results")[0];
        Assert.True(item.GetProperty("truncated").GetBoolean());
        Assert.Equal(new string('o', 32768), item.GetProperty("stdout").GetString());
        Assert.Equal(new string('e', 32768), item.GetProperty("stderr").GetString());
        JsonElement missing = await env.JsonAsync(4, [.. args, "--", Path.Combine(env.Working, "missing")], timeout.Token).ConfigureAwait(true);
        Assert.Equal("notStarted", missing.GetProperty("results")[0].GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("results")[0].GetProperty("processExitCode").ValueKind);
        JsonElement stopped = await env.JsonAsync(4, [.. args, "--timeout", "1", .. env.Program("wait")], timeout.Token).ConfigureAwait(true);
        Assert.Equal("process.timeout", stopped.GetProperty("results")[0].GetProperty("reason").GetString());
    }

    /// <summary>同じ Host にある二つの Peer は明示許可後にのみ開始し、同時要求と常駐再起動でも各一回です。</summary>
    /// <returns>計画の消費、実際の起動回数、元の受付記録の確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsumesOnePlanOnceAcrossConcurrentStartsAndRestartAsync(bool viaClientHost)
    {
        TerminalCliEnvironment env = new(viaClientHost);
        await using ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        await env.StartAsync(two: true, sameHost: true, timeout.Token).ConfigureAwait(true);
        string[] preview = [.. env.Scope, "preview", "--all-peers", .. env.Rights, "--parallel", "1", "--expect-count", "2", .. env.Program("version")];
        JsonElement plan = await env.JsonAsync(0, preview, timeout.Token).ConfigureAwait(true);
        Assert.True(plan.GetProperty("requiresSameHostApproval").GetBoolean());
        string[] selection = [.. env.Scope, "preview", "--all-peers", "--exclude-peer", "second", .. env.Rights];
        _ = await env.JsonAsync(2, [.. selection, "--expect-count", "2", .. env.Program("version")], timeout.Token).ConfigureAwait(true);
        JsonElement subset = await env.JsonAsync(0, [.. selection, "--expect-count", "1", .. env.Program("version")], timeout.Token).ConfigureAwait(true);
        Assert.Equal(1, subset.GetProperty("peerCount").GetInt32());
        Assert.Equal("terminal", subset.GetProperty("targets")[0].GetProperty("peerId").GetString());
        _ = await env.JsonAsync(2, [.. env.Scope, "targets", "--all-peers", "--exclude-peer", "missing"], timeout.Token).ConfigureAwait(true);
        string id = plan.GetProperty("planId").GetString()!;
        Assert.NotEqual(id, (await env.JsonAsync(0, preview, timeout.Token).ConfigureAwait(true)).GetProperty("planId").GetString());
        string[] start = [.. env.Scope, "start", "--plan-id", id];
        _ = await env.JsonAsync(2, start, timeout.Token).ConfigureAwait(true);
        Assert.Empty(Directory.GetFiles(env.Working, "*.started"));
        string[] confirmed = [.. start, "--allow-same-host"];
        JsonElement[] reports = await Task.WhenAll(env.JsonAsync(0, confirmed, timeout.Token), env.JsonAsync(0, confirmed, timeout.Token)).ConfigureAwait(true);
        Guid operation = reports[0].GetProperty("operationId").GetGuid();
        Assert.Equal(operation, reports[1].GetProperty("operationId").GetGuid());
        Assert.Equal(2, reports[0].GetProperty("summary").GetProperty("succeeded").GetInt32());
        Assert.Equal(2, reports[0].GetProperty("results").EnumerateArray().Select(item => item.GetProperty("requestId").GetGuid()).Distinct().Count());
        await env.Client.StopAsync(timeout.Token).ConfigureAwait(true);
        await env.Client.StartAsync(timeout.Token).ConfigureAwait(true);
        await env.WaitAsync(timeout.Token).ConfigureAwait(true);
        JsonElement again = await env.JsonAsync(0, confirmed, timeout.Token).ConfigureAwait(true);
        Assert.Equal(operation, again.GetProperty("operationId").GetGuid());
        Assert.Equal(2, Directory.GetFiles(env.Working, "*.started").Length);
        string audit = Path.Combine(env.Core.DirectoryPath, "client", "terminal-operations", "commands.log");
        JsonElement[] records = (await File.ReadAllLinesAsync(audit, timeout.Token).ConfigureAwait(true))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        JsonElement prepared = Assert.Single(records, line => line.GetProperty("action").GetString() is "preview"
            && string.Equals(line.GetProperty("planId").GetString(), id, StringComparison.Ordinal));
        Assert.Equal(2, prepared.GetProperty("targets").GetArrayLength());
        Assert.Contains(records, line => line.GetProperty("action").GetString() is "start"
            && string.Equals(line.GetProperty("operationId").GetString(), operation.ToString("D"), StringComparison.Ordinal)
            && line.GetProperty("targets").GetArrayLength() == 2);
    }
}
