using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>Web と CLI が同じユーザーのエイリアスだけを使うことを実プロセスで検証します。</summary>
public sealed class TerminalStorePowerShellProcessTests
{
    /// <summary>Core の PATH から登録を除いた状態で、実行ユーザーの PowerShell 7 を選択し起動します。</summary>
    /// <returns>他の PowerShell への暗黙の切り替えがないことの確認です。</returns>
    [StorePowerShellFact]
    public async Task UserAliasOutsideCorePathStartsInAnInteractiveTerminalAsync()
    {
        TerminalCliEnvironment env = new(viaClientHost: true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        env.Core.StartEnvironment["PATH"] = Environment.SystemDirectory;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        string alias = StorePowerShellFactAttribute.Alias;
        using HttpResponseMessage reply = await env.Client.SendAsync(HttpMethod.Get, "api/terminal/shells", null, env.Cluster, "terminal", cancellationToken: timeout.Token).ConfigureAwait(true);
        reply.EnsureSuccessStatusCode();
        TerminalShell[] web = (await reply.Content.ReadFromJsonAsync<TerminalShell[]>(ContractJson.Options, timeout.Token).ConfigureAwait(true))!;
        Assert.Single(web, item => string.Equals(item.Path, alias, StringComparison.OrdinalIgnoreCase));
        Assert.False(TerminalShell.IsUserAlias(web[0].Path));
        JsonElement catalog = await env.JsonAsync(0, [.. env.Prefix, "shells"], timeout.Token).ConfigureAwait(true);
        Assert.Equal(alias, catalog.GetProperty("storePowerShell").GetProperty("userPath").GetString(), ignoreCase: true);
        Assert.Equal(web.Select(shell => shell.Path), catalog.GetProperty("shells").EnumerateArray().Select(item => item.GetProperty("path").GetString()));

        // コマンドのエコーではなく、実際に起動したシェルが出力した値を確認します。
        string input = "'STORE-' + $PSVersionTable.PSVersion.Major + '-' + $PSHOME.Contains('WindowsApps')\rexit 0\r";
        (int code, string output, string error) = await env.RunAsync([.. env.Prefix, "open", "--shell", alias], input, timeout.Token).ConfigureAwait(true);
        Assert.True(code == 0, error + output);
        Assert.Contains("STORE-7-True", output, StringComparison.Ordinal);
        TerminalView session = Assert.Single(await env.Core.GetAsync<TerminalView[]>("terminal.list", timeout.Token).ConfigureAwait(true));
        Assert.Equal(alias, session.Shell, ignoreCase: true);
        Assert.False(session.Elevated);
        Assert.False(session.System);
    }

    /// <summary>Web の作成要求で明示したユーザー用パスと、実際に起動したパッケージを検査します。</summary>
    /// <returns>同じセッションへの再照会と Web から選択したシェルの出力を確認します。</returns>
    [StorePowerShellFact]
    public async Task WebStartsTheAliasSelectedFromTheManagementCliAsync()
    {
        TerminalCliEnvironment env = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        env.Core.StartEnvironment["PATH"] = Environment.SystemDirectory;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        JsonElement catalog = await env.JsonAsync(0, [.. env.Prefix, "shells"], timeout.Token).ConfigureAwait(true);
        string? alias = catalog.GetProperty("storePowerShell").GetProperty("userPath").GetString();
        Assert.Equal(StorePowerShellFactAttribute.Alias, alias, ignoreCase: true);
        TerminalRequest request = new(Guid.NewGuid(), Guid.NewGuid(), Shell: alias);
        using HttpResponseMessage response = await env.Client.SendAsync(HttpMethod.Post, "api/terminal/create", request, env.Cluster, "terminal", Guid.NewGuid(), timeout.Token).ConfigureAwait(true);
        response.EnsureSuccessStatusCode();
        TerminalView created = (await response.Content.ReadFromJsonAsync<TerminalView>(ContractJson.Options, timeout.Token).ConfigureAwait(true))!;
        try
        {
            Assert.Equal(alias, created.Shell);
            Assert.False(created.Elevated);
            TerminalView repeated = await env.Core.PostAsync<TerminalView>("terminal.create", request, timeout.Token).ConfigureAwait(true);
            Assert.Equal(created.StartedAt, repeated.StartedAt);
            string command = "'PACKAGE-' + $PSHOME.Contains('WindowsApps')\r";
            TerminalRequest input = request with { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(command)) };
            _ = await env.Core.NotifyAsync<TerminalView>("terminal.input", input, timeout.Token).ConfigureAwait(true);
            await CorePeer.WaitAsync(async token =>
            {
                TerminalOutput reply = await env.Core.GetAsync<TerminalOutput>("terminal.read", request, token).ConfigureAwait(true);
                return Encoding.UTF8.GetString(Convert.FromBase64String(reply.Data)).Contains("PACKAGE-True", StringComparison.Ordinal);
            }, timeout.Token).ConfigureAwait(true);
            Assert.Single(await env.Core.GetAsync<TerminalView[]>("terminal.list", timeout.Token).ConfigureAwait(true));
        }
        finally
        {
            _ = await env.Core.PostAsync<JsonElement>("terminal.close", request, timeout.Token).ConfigureAwait(true);
        }
    }

    /// <summary>別のユーザー用ディレクトリの同名ファイルを PATH に置いても、シェルには登録しません。</summary>
    /// <returns>Store 版を持たない環境でも API から不正な明示選択を拒否できることの確認です。</returns>
    [WindowsFact]
    public async Task CorePathCannotRegisterAnUnverifiedUserAliasAsync()
    {
        TerminalCliEnvironment env = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = env.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        string directory = Directory.CreateDirectory(Path.Combine(env.Working, "Microsoft", "WindowsApps")).FullName;
        string alias = Path.Combine(directory, "pwsh.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), alias);
        env.Core.StartEnvironment["PATH"] = directory + Path.PathSeparator + Environment.SystemDirectory;
        await env.StartAsync(cancellationToken: timeout.Token).ConfigureAwait(true);
        JsonElement catalog = await env.JsonAsync(0, [.. env.Prefix, "shells"], timeout.Token).ConfigureAwait(true);
        Assert.DoesNotContain(catalog.GetProperty("shells").EnumerateArray(), item => string.Equals(item.GetProperty("path").GetString(), alias, StringComparison.OrdinalIgnoreCase));
        foreach (bool elevated in new[] { false, true })
        {
            TerminalRequest create = new(Guid.NewGuid(), Guid.NewGuid(), Shell: alias, Elevated: elevated);
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Core.PostAsync<TerminalView>("terminal.create", create, timeout.Token)).ConfigureAwait(true);
        }
        Assert.Empty(await env.Core.GetAsync<TerminalView[]>("terminal.list", timeout.Token).ConfigureAwait(true));
    }
}
