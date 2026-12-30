using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>起動の合図を、別の実体や前回の起動の成功と取り違えないことを検証します。</summary>
public sealed class ClientHostStartupTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("client-startup-").FullName;

    /// <summary>別のプロセスが先に同じポートを占有しても、その応答を起動確認に使いません。</summary>
    /// <returns>起動失敗後に同じ配置で起動し直せることの確認です。</returns>
    [Fact]
    public async Task OccupiedPortDoesNotReceiveAProbeOrPreventTheNextStartAsync()
    {
        ClientHostProcess host = new(directory);
        await using ConfiguredAsyncDisposable lifetime = host.ConfigureAwait(true);
        using (TcpListener other = new(IPAddress.Loopback, host.Address.Port))
        {
            other.Start();
            await Assert.ThrowsAsync<IOException>(() => host.StartAsync());
            Assert.False(other.Pending());
        }
        await host.StartAsync();
        using HttpResponseMessage response = await host.SendAsync(HttpMethod.Get, "client/network");
        response.EnsureSuccessStatusCode();
    }

    /// <summary>前回の記録があり、別配置の ClientHost が正常に応答しても、起動した子でなければ拒否します。</summary>
    /// <returns>別配置の稼働を妨げずに検出できることの確認です。</returns>
    [Fact]
    public async Task StaleSignalDoesNotAuthorizeAnotherListenerAsync()
    {
        ClientHostProcess other = new(Path.Combine(directory, "other"));
        await using ConfiguredAsyncDisposable lifetime = other.ConfigureAwait(true);
        await other.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(directory, "host.owner"), "stale");
        using Process expected = Process.GetCurrentProcess();
        using HttpClient http = new() { BaseAddress = other.Address };
        await Assert.ThrowsAsync<IOException>(() => ClientHostProcess.WaitForStartupAsync(expected, directory, http));
        using HttpResponseMessage response = await other.SendAsync(HttpMethod.Get, "client/network");
        response.EnsureSuccessStatusCode();
    }

    /// <summary>起動通知のない間は HTTP を送らず、呼出元の取消を受け付けます。</summary>
    /// <returns>ファイルが未作成でも空でも同じ待機期限内に取り消せることの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingSignalWaitsWithoutOpeningConnectionsAsync(bool empty)
    {
        if (empty)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "host.owner"), string.Empty);
        }
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using Process expected = Process.GetCurrentProcess();
        using HttpClient http = new() { BaseAddress = new Uri($"http://{listener.LocalEndpoint}/") };
        await CancelStartupAsync(token => ClientHostProcess.WaitForStartupAsync(expected, directory, http, token));
        Assert.False(listener.Pending());
    }

    /// <summary>起動中に取り消しても、子の終了を確認して同じポートと保存先を再利用できます。</summary>
    /// <returns>取消後の再起動の確認です。</returns>
    [Fact]
    public async Task CancelledStartupReleasesTheChildAsync()
    {
        ClientHostProcess host = new(directory);
        await using ConfiguredAsyncDisposable lifetime = host.ConfigureAwait(true);
        await CancelStartupAsync(host.StartAsync);
        await host.StartAsync();
    }

    /// <summary>起動処理が最初の待機に入った時点で取り消し、終了まで待ちます。</summary>
    /// <returns>待機中の処理が取消を報告したことの確認です。</returns>
    private static async Task CancelStartupAsync(Func<CancellationToken, Task> start)
    {
        using CancellationTokenSource stop = new();
        Task pending = start(stop.Token);
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        Assert.True(pending.IsCanceled);
    }

    /// <summary>この試験の保存先だけを削除します。</summary>
    public void Dispose() => TestProcessDirectory.Delete(directory);
}
