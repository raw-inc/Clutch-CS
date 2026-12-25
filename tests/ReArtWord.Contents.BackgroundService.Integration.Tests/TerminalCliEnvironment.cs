using System.Net.Http.Json;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実行ごとの Peer と ClientHost をループバックと専用の保存領域で隔離します。</summary>
internal sealed class TerminalCliEnvironment : IAsyncDisposable
{
    private readonly int port = CorePeer.AvailablePort();
    private readonly string cluster = Guid.NewGuid().ToString("N");
    private readonly bool viaClientHost;
    private string privilege = "user";
    private CorePeer? second;

    /// <summary>本番の設定や待受を使わず、独立したクラスターを準備します。</summary>
    internal TerminalCliEnvironment(bool viaClientHost = false)
    {
        this.viaClientHost = viaClientHost;
        Core = new(cluster, "terminal", port, true, "monitor");
        Client = new(Path.Combine(Core.DirectoryPath, "client"));
        Working = Directory.CreateDirectory(Path.Combine(Core.DirectoryPath, "展示 設定")).FullName;
    }

    internal CorePeer Core
    {
        get;
    }

    internal ClientHostProcess Client
    {
        get;
    }

    internal string Working
    {
        get;
    }

    internal string Cluster => cluster;
    internal string[] Prefix => ["--cluster", cluster, "--peer", "terminal", .. Command];
    internal string[] Scope => ["--cluster", cluster, .. Command];
    private string[] Command => viaClientHost ? []
                                              : ["terminal"];
    internal string[] Rights => ["--privilege", privilege];

    /// <summary>引数ごとの区切りを保って試験アプリを指定します。</summary>
    /// <returns>実行ファイルと子側の引数です。</returns>
    internal string[] Program(string action)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string file = OperatingSystem.IsWindows() ? "dotnet.exe"
                                                  : "dotnet";

        // Windows で実行ユーザーを切り替えると、SDK が設定した一時的な DOTNET_ROOT は引き継がれません。
        // アプリの探索失敗と権限切替の失敗を区別するため、試験と同じランタイムを明示します。
        string runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        string host = Path.GetFullPath("../../../" + file, runtime);
        string path = Path.GetFullPath("../../../../ReArtWord.Contents.BackgroundService.Unit.Tests/CommandLine/FixtureHost/bin/" + configuration + "/net11.0/ContentsCommandLineFixture.dll", AppContext.BaseDirectory);
        Assert.True(File.Exists(host), host);
        Assert.True(File.Exists(path), path);
        return ["--", host, path, "--terminal-fixture", action, Working];
    }

    /// <summary>実体が Ready になるまで待ち、利用可能な権限を明示選択します。</summary>
    /// <returns>全試験用ピアの検出です。</returns>
    internal async Task StartAsync(bool two = false, bool sameHost = false, CancellationToken cancellationToken = default)
    {
        await Core.StartAsync(cancellationToken).ConfigureAwait(true);
        if (two)
        {
            string host = sameHost ? "monitor"
                                   : "projector";
            second = new(cluster, "second", port, false, host);
            await second.StartAsync(cancellationToken).ConfigureAwait(true);
        }
        await Client.StartAsync(cancellationToken).ConfigureAwait(true);
        using HttpResponseMessage binding = await Client.SendAsync(HttpMethod.Post, "client/network",
            new ClientNetworkBinding(Core.InterfaceId, "127.0.0.1", "127.255.255.255", port), cancellationToken: cancellationToken).ConfigureAwait(true);
        binding.EnsureSuccessStatusCode();
        await WaitAsync(cancellationToken).ConfigureAwait(true);

        // 既存の Web 経路を基準に、通信試験で実行できる権限を明示します。製品側に代替起動は許可しません。
        TerminalRequest request = await TerminalTestRequest.CreateAsync(Core, cancellationToken: cancellationToken).ConfigureAwait(true);
        TerminalAccess access = await Core.GetAsync<TerminalAccess>("terminal.access", cancellationToken).ConfigureAwait(true);
        TerminalPrincipal? selected = request.Elevated ? access.Administrator
                                                       : access.User;
        Assert.NotNull(selected);
        privilege = selected.Privilege;
    }

    /// <summary>一時クラスターだけの検出が完了するまで待ちます。</summary>
    /// <returns>対象ピアがすべて Ready になったことの確認です。</returns>
    internal async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        int count = second is null ? 1
                                   : 2;
        await CorePeer.WaitAsync(async token =>
        {
            using HttpResponseMessage response = await Client.SendAsync(HttpMethod.Get, "client/clusters", cancellationToken: token).ConfigureAwait(true);
            DiscoveredCluster[]? groups = await response.Content.ReadFromJsonAsync<DiscoveredCluster[]>(ClientObservationJson.Options, token).ConfigureAwait(true);
            return groups?.Any(group => string.Equals(group.ClusterId, cluster, StringComparison.Ordinal) && group.Peers.Count == count
                && group.Peers.All(peer => peer.Status == EPeerStatus.Ready)) == true;
        }, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>ClientHost では必ず先頭に terminal を置き、管理 CLI では接続先の後に置きます。</summary>
    /// <returns>実際に起動したプロセスの終了コードと出力です。</returns>
    internal Task<(int Code, string Output, string Error)> RunAsync(string[] args, string input, CancellationToken cancellationToken = default)
    {
        string url = Client.Address.AbsoluteUri;
        if (viaClientHost)
        {
            return ManagementCliProcess.RunExecutableAsync(Client.Executable, ["terminal", "--url", url, .. args], input, cancellationToken);
        }
        return ManagementCliProcess.RunWithInputAsync(url, args, input, cancellationToken);
    }

    /// <summary>実行ファイルを通して JSON の終了コードと OS の終了コードを照合します。</summary>
    /// <returns>指定した終了コードの応答です。</returns>
    internal async Task<JsonElement> JsonAsync(int expected, string[] args, CancellationToken cancellationToken = default)
    {
        (int code, string output, string error) = await RunAsync(["--json", .. args], "", cancellationToken).ConfigureAwait(true);
        Assert.True(code == expected, $"{code} != {expected}: {error} {output[..Math.Min(output.Length, 300)]}");
        JsonElement value = JsonSerializer.Deserialize<JsonElement>(output);
        string field = "exitCode";
        if (value.TryGetProperty(field, out JsonElement reported))
        {
            Assert.Equal(code, reported.GetInt32());
        }
        return value;
    }

    /// <summary>接続先と起動した試験用プロセスを停止し、一時配置を回収します。</summary>
    /// <returns>全プロセスの停止確認です。</returns>
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await ((IAsyncDisposable)Client).DisposeAsync().ConfigureAwait(true);
        if (second is not null)
        {
            await ((IAsyncDisposable)second).DisposeAsync().ConfigureAwait(true);
        }
        await ((IAsyncDisposable)Core).DisposeAsync().ConfigureAwait(true);
    }
}
