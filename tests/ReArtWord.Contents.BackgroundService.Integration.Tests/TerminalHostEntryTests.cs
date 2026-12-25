using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>ClientHost の Terminal 呼び出しと常駐起動が互いの状態を変更しないことを確認します。</summary>
public sealed class TerminalHostEntryTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("terminal-host-").FullName;

    /// <summary>ヘルプ、入力エラー、接続不能がいずれも常駐起動にならないことを確認します。</summary>
    /// <returns>試験用の保存先と起動済みの Web サーバーの確認です。</returns>
    [Fact]
    public async Task OnlyTheLeadingCommandSelectsTerminalAsync()
    {
        ClientHostProcess server = new("terminal") { WorkingDirectory = directory };
        await using ConfiguredAsyncDisposable lifetime = server.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        string url = server.Address.AbsoluteUri;
        string invalidState = Path.Combine(directory, "unused");
        string[] target = ["--url", url, "--peer", "studio/render"];
        (int help, string output, _) = await InvokeAsync(["terminal", "--help"]).ConfigureAwait(true);
        Assert.Equal(0, help);
        Assert.Contains("Clutch-CS.ClientHost terminal", output, StringComparison.Ordinal);
        Assert.Contains("ReArtWord.Contents.BackgroundService.CommandLine", output, StringComparison.Ordinal);
        Assert.Equal(2, (await InvokeAsync(["terminal", "status-typo", .. target]).ConfigureAwait(true)).Code);
        Assert.Equal(2, (await InvokeAsync(["terminal", "shells", "--peer", "studio/render"]).ConfigureAwait(true)).Code);
        Assert.Equal(2, (await InvokeAsync(["terminal", "shells", "--url", url + "extra", "--peer", "studio/render"]).ConfigureAwait(true)).Code);
        Assert.Equal(2, (await InvokeAsync(["terminal", "targets", .. target, "--state", invalidState]).ConfigureAwait(true)).Code);
        Assert.Equal(1, (await InvokeAsync(["--state", invalidState, "terminal", "--help"]).ConfigureAwait(true)).Code);
        Assert.Equal(1, (await InvokeAsync(["--url", url, "cluster", "list"]).ConfigureAwait(true)).Code);
        (int offline, _, string reason) = await InvokeAsync(["terminal", "shells", .. target]).ConfigureAwait(true);
        Assert.Equal(6, offline);
        Assert.Contains(url, reason, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(directory));

        // --state terminal は相対パスです。別プロセスのヘルプや引数エラーの後も同じ実体が応答します。
        await server.StartAsync(timeout.Token).ConfigureAwait(true);
        string state = Path.Combine(directory, "terminal");
        Assert.True(File.Exists(Path.Combine(state, "host.lock")));
        ClientUpdateHealth before = await HealthAsync().ConfigureAwait(true);
        Assert.Equal(0, (await InvokeAsync(["terminal", "--help"]).ConfigureAwait(true)).Code);
        Assert.Equal(2, (await InvokeAsync(["terminal", "exec", .. target, "-it", "--json", "--", "not-started"]).ConfigureAwait(true)).Code);
        Assert.Equal(2, (await InvokeAsync(["terminal", "targets", "--url", url, "--cluster", "none", "--all-peers"]).ConfigureAwait(true)).Code);
        Assert.Equal(1, (await InvokeAsync(["--state", state, "--listen", url]).ConfigureAwait(true)).Code);
        Assert.Equal(before, await HealthAsync().ConfigureAwait(true));
        Assert.False(Directory.Exists(invalidState));

        Task<(int Code, string Output, string Error)> InvokeAsync(string[] args)
            => ManagementCliProcess.RunExecutableAsync(server.Executable, args, "", timeout.Token);

        async Task<ClientUpdateHealth> HealthAsync()
        {
            using HttpResponseMessage health = await server.SendAsync(HttpMethod.Get, "client/health", cancellationToken: timeout.Token).ConfigureAwait(true);
            health.EnsureSuccessStatusCode();
            return Assert.IsType<ClientUpdateHealth>(await health.Content.ReadFromJsonAsync<ClientUpdateHealth>(ContractJson.Options, timeout.Token).ConfigureAwait(true));
        }
    }

    /// <summary>試験用の常駐プロセスが終了してから専用の保存先を回収します。</summary>
    public void Dispose() => TestProcessDirectory.Delete(directory);
}
