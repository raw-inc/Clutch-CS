using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>同一の実行ファイルで複数の管理画面を配信しても、指定された保存先だけを開きます。</summary>
public sealed class ManualClientLaunchTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("manual client-").FullName;

    /// <summary>どちらも応答する状態で保存先と URL を入れ替え、誤った画面を拒否します。</summary>
    /// <returns>再実行の終了コードと、元の両プロセスが引き続き応答することの確認です。</returns>
    [Fact]
    public async Task ReopenRequiresTheProfileThatOwnsTheListenerAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        string first = Path.Combine(directory, "profile A");
        string second = Path.Combine(directory, "profile B");
        ClientHostProcess a = new(first) { AppearancePath = Path.Combine(first, "appearance.json") };
        await using ConfiguredAsyncDisposable firstLifetime = a.ConfigureAwait(true);
        await a.StartAsync(timeout.Token);
        ClientHostProcess b = new(second) { AppearancePath = Path.Combine(second, "appearance.json") };
        await using ConfiguredAsyncDisposable secondLifetime = b.ConfigureAwait(true);
        await b.StartAsync(timeout.Token);
        Assert.Equal(a.Executable, b.Executable);
        Assert.NotEqual(a.Address, b.Address);
        ClientUpdateHealth ownerA = await HealthAsync(a, timeout.Token);
        ClientUpdateHealth ownerB = await HealthAsync(b, timeout.Token);
        Assert.NotEqual(ownerA.Process, ownerB.Process);

        Assert.Equal(1, await ReopenAsync(first, b.Address));
        Assert.Equal(1, await ReopenAsync(second, a.Address));
        Assert.Equal(0, await ReopenAsync(first, a.Address));
        Assert.Equal(0, await ReopenAsync(second, b.Address));
        Assert.Equal(ownerA, await HealthAsync(a, timeout.Token));
        Assert.Equal(ownerB, await HealthAsync(b, timeout.Token));

        async Task<int> ReopenAsync(string state, Uri url)
        {
            string[] args = ["--state", state, "--appearance", Path.Combine(state, "appearance.json"), "--listen", url.AbsoluteUri];
            return (await ManagementCliProcess.RunExecutableAsync(a.Executable, args, null, timeout.Token).ConfigureAwait(false)).Code;
        }
    }

    /// <summary>所有記録だけをコピーしても、別の保存先を使うプロセスは再利用できません。</summary>
    /// <returns>対応する配信元のない排他ロックを、正常な起動と誤認しないことの確認です。</returns>
    [Fact]
    public async Task CopiedOwnerAndUnrelatedLockCannotAuthorizeReopenAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        string source = Path.Combine(directory, "source");
        ClientHostProcess host = new(source);
        await using ConfiguredAsyncDisposable lifetime = host.ConfigureAwait(true);
        await host.StartAsync(timeout.Token);
        string target = Directory.CreateDirectory(Path.Combine(directory, "copy")).FullName;
        using FileStream unrelated = new(Path.Combine(target, "host.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using FileStream owner = new(Path.Combine(source, "host.owner"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] copy = new byte[owner.Length];
        await owner.ReadExactlyAsync(copy, timeout.Token);
        await File.WriteAllBytesAsync(Path.Combine(target, "host.owner"), copy, timeout.Token);
        string[] args = ["open", "--state", target, "--appearance", Path.Combine(target, "appearance.json"), "--listen", host.Address.AbsoluteUri];
        Assert.Equal(1, (await ManagementCliProcess.RunExecutableAsync(host.Executable, args, null, timeout.Token)).Code);
        Assert.False(File.Exists(Path.Combine(target, "branding.json")));
    }

    /// <summary>生成した起動ファイルを実行し、別の保存先の URL でブラウザーを開かないことを確認します。</summary>
    /// <returns>起動中の保存先の取り違えと、新規起動時の待受競合をどちらも拒否した結果です。</returns>
    [Fact]
    public async Task LauncherRejectsAnotherProfilesPortAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        Guid id = Guid.NewGuid();
        string parent = Path.Combine(directory, ".local", "share", "Clutch-CS");
        if (OperatingSystem.IsWindows())
        {
            parent = Path.Combine(directory, "ReArtWord", "Contents");
        }
        ClientHostProcess a = new(Path.Combine(parent, id.ToString("N")));
        await using ConfiguredAsyncDisposable firstLifetime = a.ConfigureAwait(true);
        await a.StartAsync(timeout.Token);
        ClientHostProcess b = new(Path.Combine(directory, "other"));
        await using ConfiguredAsyncDisposable secondLifetime = b.ConfigureAwait(true);
        await b.StartAsync(timeout.Token);
        ClientUpdateHealth expected = await HealthAsync(b, timeout.Token);
        string marker = Path.Combine(directory, "opened");
        ProcessStartInfo start = new() { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsWindows())
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Arguments = "/d /c Open-Client.cmd";
            start.Environment["LOCALAPPDATA"] = directory;
        }
        else
        {
            start.FileName = Path.Combine(directory, "open-client.sh");
            start.Environment["HOME"] = directory;
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            string opener = "xdg-open";
            if (OperatingSystem.IsMacOS())
            {
                opener = "open";
            }
            string stub = Path.Combine(directory, opener);
            await File.WriteAllTextAsync(stub, "#!/bin/sh\nprintf '%s' \"$1\" > \"$HOME/opened\"\n", timeout.Token);
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        WebClientInstallation client = new(id, directory, a.Executable, b.Address.Port, true);
        await ClientLaunchFiles.WriteClientAsync(client, timeout.Token);
        Assert.NotEqual(0, await RunAsync());
        Assert.False(File.Exists(marker));
        await ClientLaunchFiles.WriteClientAsync(client with { InstallationId = Guid.NewGuid() }, timeout.Token);
        Assert.NotEqual(0, await RunAsync());
        Assert.False(File.Exists(marker));
        Assert.Equal(expected, await HealthAsync(b, timeout.Token));
        if (!OperatingSystem.IsWindows())
        {
            await ClientLaunchFiles.WriteClientAsync(client with { Port = a.Address.Port }, timeout.Token);
            Assert.Equal(0, await RunAsync());
            Assert.Equal(a.Address.AbsoluteUri, await File.ReadAllTextAsync(marker, timeout.Token));
        }

        async Task<int> RunAsync()
        {
            using Process launcher = Process.Start(start)!;
            await ProcessCompletion.WaitAsync(launcher, timeout.Token).ConfigureAwait(false);
            return launcher.ExitCode;
        }
    }

    /// <summary>実際に応答したプロセスを特定します。</summary>
    /// <returns>ClientHost の稼働情報です。</returns>
    private static async Task<ClientUpdateHealth> HealthAsync(ClientHostProcess host, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await host.SendAsync(HttpMethod.Get, "client/health", cancellationToken: cancellationToken).ConfigureAwait(false);
        return Assert.IsType<ClientUpdateHealth>(await response.Content.ReadFromJsonAsync<ClientUpdateHealth>(ContractJson.Options, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>両プロセスの終了後に保存先を回収します。</summary>
    public void Dispose() => TestProcessDirectory.Delete(directory);
}
