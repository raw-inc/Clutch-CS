using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>Coreとは別の実ClientHostプロセスを所有する試験用境界です。</summary>
internal sealed class ClientHostProcess : IAsyncDisposable
{
    private readonly string stateDirectory;
    private readonly HttpClientHandler handler = new() { UseProxy = false, AllowAutoRedirect = false, CheckCertificateRevocationList = true };
    private readonly HttpClient client;
    private Process? process;

    /// <summary>常駐起動と Terminal 呼び出しの両方に使うビルド済みの実行ファイルです。</summary>
    internal string Executable
    {
        get;
    }

    /// <summary>相対パスの解決を検証するときだけ試験専用のディレクトリを指定します。</summary>
    internal string WorkingDirectory
    {
        get; init;
    } = string.Empty;

    /// <summary>旧配置の起動ファイルから渡される表示設定です。</summary>
    internal string? AppearancePath
    {
        get; init;
    }

    /// <summary>試験で所有するHostの同一origin接続先です。</summary>
    internal Uri Address => client.BaseAddress!;

    /// <summary>専用の保存先とローカル待受を割り当てます。</summary>
    public ClientHostProcess(string stateDirectory)
    {
        this.stateDirectory = stateDirectory;
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string root = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        string suffix = string.Empty;
        if (OperatingSystem.IsWindows())
        {
            suffix = ".exe";
        }
        Executable = Path.Combine(root, "src", "ReArtWord.Contents.BackgroundService.ClientHost", "bin", configuration, "net11.0", "Clutch-CS.ClientHost" + suffix);
        client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri($"http://127.0.0.1:{CorePeer.AvailablePort(tcp: true)}/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    /// <summary>画面HostのNIC APIが応答するまで待ちます。</summary>
    /// <returns>ローカルHostの起動確認です。</returns>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (process is not null)
        {
            throw new InvalidOperationException("前の ClientHost を停止してから起動してください。");
        }
        string state = string.IsNullOrEmpty(WorkingDirectory) ? Path.GetFullPath(stateDirectory)
                                                              : Path.GetFullPath(stateDirectory, Path.GetFullPath(WorkingDirectory));
        ProcessStartInfo start = new(Executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = WorkingDirectory };
        foreach (string argument in new[] { "--listen", client.BaseAddress!.AbsoluteUri, "--state", stateDirectory })
        {
            start.ArgumentList.Add(argument);
        }
        if (AppearancePath is not null)
        {
            start.ArgumentList.Add("--appearance");
            start.ArgumentList.Add(AppearancePath);
        }
        process = Process.Start(start) ?? throw new IOException("ClientHostを起動できません。");
        bool ready = false;
        try
        {
            await WaitForStartupAsync(process, state, client, cancellationToken).ConfigureAwait(false);
            ready = true;
        }
        finally
        {
            if (!ready)
            {
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>待受を開始した子と、指定した保存先・URL で応答する実体が同じか確かめます。</summary>
    /// <returns>起動した子とネットワーク設定 API の確認です。</returns>
    internal static Task WaitForStartupAsync(Process launched, string state, HttpClient http, CancellationToken cancellationToken = default)
    {
        // Windows では待受前の接続が再試行を待ち、起動済みでも最初の応答が遅れます。
        // ClientHost が待受開始後に書き込むファイルは照会の合図にだけ使い、内容は読みません。
        FileInfo owner = new(Path.Combine(state, "host.owner"));
        return CorePeer.WaitAsync(async token =>
        {
            if (ProcessCompletion.HasExited(launched))
            {
                throw new IOException("ClientHostが起動中に終了しました。");
            }
            owner.Refresh();
            if (!owner.Exists || owner.Length == 0)
            {
                return false;
            }
            try
            {
                ClientUpdateHealth? health = await http.GetFromJsonAsync<ClientUpdateHealth>(new Uri("client/health", UriKind.Relative), ContractJson.Options, token).ConfigureAwait(false);

                // 前回のファイルが残る場合があるので、起動時のハンドルで子の生存も前後に確認します。
                // 応答の PID が一致していても、途中で子が終了していれば起動成功とはみなしません。
                if (health?.Process?.ProcessId != launched.Id)
                {
                    throw new IOException("異なる ClientHost が応答しました。");
                }
                using HttpResponseMessage response = await http.GetAsync(new Uri("client/network", UriKind.Relative), token).ConfigureAwait(false);
                return response.IsSuccessStatusCode && !ProcessCompletion.HasExited(launched);
            }
            catch (HttpRequestException)
            {
                return false;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // HTTP一回の期限だけでは、起動確認全体を終了しません。
                return false;
            }
        }, cancellationToken);
    }

    /// <summary>選択対象と元要求IDを各要求に明示します。</summary>
    /// <returns>画面Hostが実UDPで受信した結果です。</returns>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? clusterId = null, string? peerId = null, Guid? requestId = null, CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = new(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: ContractJson.Options);
        }
        SetTargetHeaders(request, clusterId, peerId);
        if (requestId is not null)
        {
            request.Headers.Add("X-Contents-Request", requestId.Value.ToString("D"));
        }
        return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>再照会時も同じ起動回を指定し、同名の別プロセスから結果を受け取りません。</summary>
    /// <returns>指定した Peer への読み取り専用要求の応答です。</returns>
    internal async Task<HttpResponseMessage> InspectAsync(string path, string clusterId, string peerId, Guid instanceId, CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        SetTargetHeaders(request, clusterId, peerId);
        request.Headers.Add("X-Contents-Instance", instanceId.ToString("D"));
        return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>所有ClientHostだけを終了します。</summary>
    /// <returns>実プロセスの停止です。</returns>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (process is not null)
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
            await ProcessCompletion.WaitAsync(process, cancellationToken).ConfigureAwait(false);
            process.Dispose();
            process = null;
        }
    }

    /// <summary>試験で所有するGUI HostとHTTP資源を解放します。</summary>
    /// <returns>所有資源の停止です。</returns>
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
            handler.Dispose();
        }
    }

    /// <summary>明示された接続先だけを要求に含めます。</summary>
    private static void SetTargetHeaders(HttpRequestMessage request, string? clusterId, string? peerId)
    {
        if (clusterId is not null)
        {
            request.Headers.Add("X-Contents-Cluster", clusterId);
        }
        if (peerId is not null)
        {
            request.Headers.Add("X-Contents-Peer", peerId);
        }
    }
}
