using System.Diagnostics;
using System.Net.Http.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Installation;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>日本語を含む配置先から、Windows の起動ファイルで管理画面を開きます。</summary>
public sealed class WindowsClientLaunchTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("launch-").FullName;

    /// <summary>旧配置と独立配置で、直接起動とクラスターからの転送を実際の cmd で確認します。</summary>
    /// <returns>初回の表示設定、再実行時の実体、待受先が異なる場合の失敗の確認です。</returns>
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualAndLinkedLaunchersPreserveJapanesePathsAsync(bool independent)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        string cluster = Directory.CreateDirectory(Path.Combine(directory, "展示 会場 & (東)")).FullName;
        string root = Path.Combine(cluster, "client");
        string program = Path.Combine(root, "app %TEMP% !test!");
        if (independent)
        {
            root = Path.Combine(directory, "共用 画面 & %TEMP% !test!");
            program = Path.Combine(root, "実行ファイル");
        }
        string profile = Directory.CreateDirectory(Path.Combine(directory, "利用者 設定")).FullName;
        string config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        await ClientUpdateInstallation.CopyBuildAsync("ClientHost", program, timeout.Token).ConfigureAwait(true);
        WebClientInstallation client = new(Guid.NewGuid(), root, "Clutch-CS.ClientHost.exe", CorePeer.AvailablePort(tcp: true), true, ProgramDirectory: program);
        await InstallationFiles.WriteAsync(Path.Combine(root, WebClientCatalog.RecordName), client, timeout.Token).ConfigureAwait(true);
        await InstallationFiles.WriteAsync(Path.Combine(config, "appearance.json"), new ClientAppearance("展示会場", "管理画面"), timeout.Token).ConfigureAwait(true);
        await ClientLaunchFiles.WriteLinkAsync(cluster, client, timeout.Token).ConfigureAwait(true);
        using HttpClient http = new() { BaseAddress = ClientLaunchFiles.GetUrl(client.Port) };
        string opened = Path.Combine(directory, "opened.txt");
        try
        {
            await PrepareLauncherAsync(client, timeout.Token).ConfigureAwait(true);
            Assert.Equal(0, await RunAsync(root, profile, opened, timeout.Token).ConfigureAwait(true));
            Assert.Equal(http.BaseAddress.AbsoluteUri, (await File.ReadAllTextAsync(opened, timeout.Token).ConfigureAwait(true)).Trim());
            ClientUpdateHealth? first = await http.GetFromJsonAsync<ClientUpdateHealth>(new Uri("client/health", UriKind.Relative), ContractJson.Options, timeout.Token).ConfigureAwait(true);
            Assert.NotNull(first);
            ClientBranding? branding = await http.GetFromJsonAsync<ClientBranding>(new Uri("client/branding", UriKind.Relative), ContractJson.Options, timeout.Token).ConfigureAwait(true);
            Assert.Equal("展示会場", branding!.ContentsName);
            Assert.Equal("管理画面", branding.Subtitle);
            Assert.True(File.Exists(Path.Combine(profile, "ReArtWord", "Contents", client.InstallationId.ToString("N"), "branding.json")));

            File.Delete(opened);
            Assert.Equal(0, await RunAsync(cluster, profile, opened, timeout.Token).ConfigureAwait(true));
            Assert.Equal(http.BaseAddress.AbsoluteUri, (await File.ReadAllTextAsync(opened, timeout.Token).ConfigureAwait(true)).Trim());
            Assert.Equal(first, await http.GetFromJsonAsync<ClientUpdateHealth>(new Uri("client/health", UriKind.Relative), ContractJson.Options, timeout.Token).ConfigureAwait(true));

            File.Delete(opened);
            await PrepareLauncherAsync(client with { Port = CorePeer.AvailablePort(tcp: true) }, timeout.Token).ConfigureAwait(true);
            Assert.NotEqual(0, await RunAsync(cluster, profile, opened, timeout.Token).ConfigureAwait(true));
            Assert.False(File.Exists(opened));
        }
        finally
        {
            await UpdateTestProcess.StopAsync(Path.Combine(program, client.EntryPoint), false).ConfigureAwait(true);
        }
    }

    /// <summary>ブラウザーを開く最後の行だけを、同じ URL の記録に置き換えます。</summary>
    /// <returns>実際の ClientHost を呼び出す試験用の起動ファイルです。</returns>
    private static async Task PrepareLauncherAsync(WebClientInstallation client, CancellationToken cancellationToken = default)
    {
        await ClientLaunchFiles.WriteClientAsync(client, cancellationToken).ConfigureAwait(false);
        string path = Path.Combine(client.Root, "Open-Client.cmd");
        string script = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        string opener = "start \"\" " + ClientLaunchFiles.GetUrl(client.Port).AbsoluteUri + "\r\n";
        Assert.EndsWith(opener, script, StringComparison.Ordinal);
        string capture = "> \"%ClutchTestOpened%\" echo " + ClientLaunchFiles.GetUrl(client.Port).AbsoluteUri + "\r\n";
        await File.WriteAllTextAsync(path, script[..^opener.Length] + capture, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>起動元とは異なる作業フォルダーで、コードページ 932 の cmd を実行します。</summary>
    /// <returns>リンク先を含む起動ファイルの終了コードです。</returns>
    private async Task<int> RunAsync(string root, string profile, string opened, CancellationToken cancellationToken = default)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            Arguments = "/d /v:off /s /c \"chcp 932 >nul && \"%ClutchTestLauncher%\"\"",
        };

        start.Environment["LOCALAPPDATA"] = profile;
        start.Environment["ClutchTestLauncher"] = Path.Combine(root, "Open-Client.cmd");
        start.Environment["ClutchTestOpened"] = opened;
        using Process command = Process.Start(start)!;
        await ProcessCompletion.WaitAsync(command, cancellationToken).ConfigureAwait(false);
        return command.ExitCode;
    }

    /// <summary>試験用の配置と利用者設定を削除します。</summary>
    public void Dispose() => TestProcessDirectory.Delete(directory);
}
