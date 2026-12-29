using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Fleet;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.ClientHost.Availability;
using ReArtWord.Contents.BackgroundService.ClientHost.Management;
using ReArtWord.Contents.BackgroundService.ClientHost.Management.Overview;
using ReArtWord.Contents.BackgroundService.ClientHost.Networking;
using ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Observers;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

namespace ReArtWord.Contents.BackgroundService.ClientHost;

/// <summary>Coreとは独立して終了できるBlazorクライアント配信Hostです。</summary>
internal static class Program
{
    /// <summary>先頭が terminal の場合は起動中の ClientHost へ接続し、それ以外は Web 画面と管理 API を提供します。</summary>
    /// <returns>Terminal は管理 CLI と同じ終了コード、常駐時は正常終了なら 0、異常終了なら 1 です。</returns>
    // 抑制理由: Main でホストの非同期終了を待ち、起動時と稼働中の例外を終了コードに変換します。
    [SuppressMessage("Reliability", "CA2007", Justification = "同期contextのないentrypointでawait usingによるHost終了を確認します。"),
     SuppressMessage("Design", "CA1031", Justification = "起動前後の障害を区別し、秘密を含み得る例外本文は表示しません。")]
    private static async Task<int> Main(string[] args)
    {
        // 操作側は設定や host.lock を開きません。--state terminal のような保存先の指定とは区別します。
        bool terminal = args is ["terminal", ..];
        if (terminal)
        {
            return await ManagementTransport.Terminal.Commands.TerminalCli.RunAsync(args).ConfigureAwait(false);
        }

        bool started = false;
        try
        {
            ClientHostOptions options = ClientHostOptions.Parse(args);
            Directory.CreateDirectory(options.StateDirectory);
            using FileStream? instance = await OpenInstanceAsync(options, CancellationToken.None).ConfigureAwait(false);
            if (instance is null)
            {
                return 0;
            }

            // 旧配置ではセットアップを実行した管理者と、画面を開く利用者が異なることがあります。
            if (options.AppearancePath is not null)
            {
                await WebClientProfile.InitializeBrandingAsync(options.StateDirectory, options.AppearancePath, CancellationToken.None).ConfigureAwait(false);
            }
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            string serviceName = WebClientProfile.ReadServiceName(options.StateDirectory) ?? "Clutch-CS Web Client";
            builder.Services.AddWindowsService(service => service.ServiceName = serviceName);
            builder.Services.AddSystemd();
            builder.WebHost.UseUrls(options.Listen.AbsoluteUri);
            builder.WebHost.UseStaticWebAssets();
            builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 4 * 1024 * 1024);
            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                json.SerializerOptions.PropertyNameCaseInsensitive = false;
                json.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
                json.SerializerOptions.RespectNullableAnnotations = true;
                json.SerializerOptions.RespectRequiredConstructorParameters = true;
                json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                json.SerializerOptions.Converters.Add(new PeerObservationJsonConverter());
            });

            builder.Services.AddSingleton(_ => new ObserverConnection(options.StateDirectory));
            builder.Services.AddSingleton<DashboardCache>();
            builder.Services.AddSingleton<DashboardHostStore>();
            builder.Services.AddSingleton<Logs.LogExportJobs>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<Logs.LogExportJobs>());
            builder.Services.AddSingleton<Updates.Fleet.FleetUpdatePlanner>();
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(_ => new Scripting.PackageRegistryClient(Path.Combine(options.StateDirectory, "package-search")));
            builder.Services.AddSingleton<Updates.ClientUpdateLauncher>();
            builder.Services.AddHostedService(provider => new Infrastructure.Updates.Releases.UpdateRetentionWorker(provider.GetRequiredService<Updates.ClientUpdateLauncher>().TrimAsync));
            builder.Services.AddSingleton(_ => new Updates.Fleet.FleetUpdateStore(options.StateDirectory));
            builder.Services.AddSingleton<IFleetUpdateRemote>(services =>
            {
                ObserverConnection connection = services.GetRequiredService<ObserverConnection>();
                return new UdpFleetUpdateRemote(connection.FindObserver, connection.GetClusters);
            });

            builder.Services.AddSingleton<Updates.Fleet.FleetUpdates>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<Updates.Fleet.FleetUpdates>());
            builder.Services.AddSingleton<Updates.Fleet.FleetUpdateEvents>();
            builder.Services.AddSingleton<Updates.Fleet.FleetUpdateVisibility>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<Updates.Fleet.FleetUpdateEvents>());
            builder.Services.AddSingleton(provider => new PeerManagementClient(provider.GetRequiredService<ObserverConnection>().FindObserver));
            builder.Services.AddSingleton<Files.SharedTransfers>();
            builder.Services.AddSingleton<Terminal.TerminalCatalog>();
            builder.Services.AddSingleton<TerminalPeers>();
            builder.Services.AddSingleton<TerminalLedger>();
            builder.Services.AddSingleton<TerminalBatches>();
            builder.Services.AddSingleton<TerminalSharing>();
            builder.Services.AddSingleton<TerminalEndpoint>();
            builder.Services.AddSingleton<TerminalLocalHost>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<TerminalLocalHost>());
            builder.Services.AddHostedService(provider => provider.GetRequiredService<Files.SharedTransfers>());
            builder.Services.AddHostedService(provider => provider.GetRequiredService<DashboardCache>());
            builder.Services.AddSingleton(_ => new ClientCommandLedger(options.StateDirectory));
            builder.Services.AddSingleton<DeviceManagement.DeviceRemote>();
            builder.Services.AddSingleton<DeviceManagement.IDeviceRemote>(provider => provider.GetRequiredService<DeviceManagement.DeviceRemote>());
            builder.Services.AddSingleton<DeviceManagement.WakeHostCache>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<DeviceManagement.WakeHostCache>());
            builder.Services.AddSingleton<DeviceManagement.WakeHostDispatch>();
            builder.Services.AddSingleton<DeviceManagement.HostPowerScheduleRemote>();
            builder.Services.AddSingleton(_ => new DeviceManagement.DeviceBatchStore(options.StateDirectory));
            builder.Services.AddSingleton<DeviceManagement.DeviceBatches>();
            builder.Services.AddHostedService(provider => provider.GetRequiredService<DeviceManagement.DeviceBatches>());
            builder.Services.AddSingleton<IInternalDataRemote, ObserverInternalDataRemote>();
            builder.Services.AddSingleton(provider => new InternalDataBridge(provider.GetRequiredService<IInternalDataRemote>(), options.StateDirectory));
            await using WebApplication app = builder.Build();
            await app.Services.GetRequiredService<ObserverConnection>().InitializeAsync().ConfigureAwait(false);
            SignalScope.SignalScopeTransport.RememberPeer(app);
            ClientHttpPolicy.Configure(app);
            app.Use((HttpContext context, RequestDelegate next) => ClientErrors.HandleAsync(context, next, context.RequestAborted));
            app.UseBlazorFrameworkFiles();
            app.UseDefaultFiles();
            app.UseStaticFiles();
            ClientRoutes.Map(app);
            DeviceManagement.DeviceRoutes.Map(app);
            Desktop.DesktopRoutes.Map(app);
            Terminal.TerminalRoutes.Map(app);
            app.MapGet("/client/terminal/local", (HttpContext context, TerminalLocalHost terminal) => terminal.Discover(context));
            SignalScope.SignalScopeRoutes.Map(app);
            States.StateStreamRoutes.Map(app);
            Files.BrowserFileDownloads.Map(app);
            Logs.LogExportRoutes.Map(app);
            Files.BrowserFileUploads.Map(app);
            BrandingRoutes.Map(app, options.StateDirectory);
            Updates.Fleet.FleetUpdateRoutes.Map(app);
            app.MapGet("/client/health", () => Updates.ClientUpdateLauncher.Health);
            app.MapGet("/", (IWebHostEnvironment environment) => Results.Stream(environment.WebRootFileProvider.GetFileInfo("ui-start.html").CreateReadStream(), "text/html; charset=utf-8"));
            app.MapGet("/client/transfers", (Files.SharedTransfers transfers) => transfers.Read().Jobs);
            app.MapGet("/client/transfers/state", (int? offset, Files.SharedTransfers transfers) => transfers.Read(offset ?? 0));
            app.MapGet("/client/transfers/active-count", (Files.SharedTransfers transfers) => transfers.ActiveCount);
            app.MapGet("/client/transfers/progress", (Files.SharedTransfers transfers) => transfers.Read(progress: true));
            app.MapPost("/client/transfers", (Contracts.Files.Transfers.FileTransferRequest request, Files.SharedTransfers transfers, CancellationToken cancellation) => transfers.EnqueueAsync(request, cancellation));
            app.MapGet("/client/dashboard", (HttpContext context, DashboardCache cache, Guid? after, bool? compact) =>
                cache.Read(context.Request.Headers["X-Contents-Cluster"].ToString(), context.Request.Headers["X-Contents-Peer"].ToString(), after, compact: compact == true));
            app.MapPost("/client/dashboard/batch", (Contracts.Management.Overview.DashboardSnapshotQuery[] queries, DashboardCache cache, bool? compact) => cache.ReadMany(queries, compact == true));
            app.MapGet("/client/dashboard/health", (HttpContext context, DashboardCache cache) =>
                cache.Read(context.Request.Headers["X-Contents-Cluster"].ToString(), context.Request.Headers["X-Contents-Peer"].ToString())?.Health);
            app.MapGet("/client/dashboard/status", (HttpContext context, DashboardCache cache) =>
                cache.Read(context.Request.Headers["X-Contents-Cluster"].ToString(), context.Request.Headers["X-Contents-Peer"].ToString())?.Status);
            DomainRoutes.Map(app);
            ArchiveDownloadRoutes.Map(app);
            app.MapPost("/client/script-packages/search", (Contracts.Scripting.Packages.ScriptPackageSearchRequest request, Scripting.PackageRegistryClient registry, CancellationToken cancellation) => registry.SearchAsync(request, cancellation));
            app.MapPost("/client/script-packages/details", (Contracts.Scripting.Packages.ScriptPackageDetailsRequest request, Scripting.PackageRegistryClient registry, CancellationToken cancellation) => registry.DetailsAsync(request, cancellation));
            InternalDataRoutes.Map(app);
            app.MapFallback("/api/{**path}", () => Results.NotFound());
            app.MapFallback("/client/{**path}", () => Results.NotFound());
            app.MapFallbackToFile("index.html");
            await app.StartAsync().ConfigureAwait(false);
            started = true;
            await app.WaitForShutdownAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception)
        {
            // .NET 11 では常駐処理の例外が停止待ちにも伝わるため、起動後の障害と設定エラーを区別します。
            // https://learn.microsoft.com/dotnet/core/compatibility/extensions/11/ihost-runasync-stopasync-throw-backgroundservice-failure
            if (started)
            {
                await Console.Error.WriteLineAsync($"ClientHost の稼働中または停止処理中にエラーが発生しました（{exception.GetType().Name}）。").ConfigureAwait(false);
                return 1;
            }
            await Console.Error.WriteLineAsync($"ClientHost を起動できません（{exception.GetType().Name}）。待受アドレス、保存先、表示設定と配布ファイルを確認してください。").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>旧配置の起動ファイルを再実行した場合だけ、起動済みの画面を開けるか確認します。</summary>
    /// <returns>保存先のロック、同じ実行ファイルが指定した URL で応答していれば null です。</returns>
    private static async Task<FileStream?> OpenInstanceAsync(ClientHostOptions options, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(options.StateDirectory, "host.lock");
        IOException conflict;
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when (options.AppearancePath is not null && File.Exists(path))
        {
            conflict = exception;
        }

        using HttpClientHandler handler = new() { AllowAutoRedirect = false, UseProxy = false, CheckCertificateRevocationList = true };
        using HttpClient http = new(handler, disposeHandler: false) { Timeout = InstallationDefaults.RequestTimeout };
        ClientUpdateHealth? health = await http.GetFromJsonAsync<ClientUpdateHealth>(new Uri(options.Listen, "client/health"), ContractJson.Options, cancellationToken).ConfigureAwait(false);
        if (health is not null && Environment.ProcessPath is string executable)
        {
            using Process process = Process.GetProcessById(health.Process.ProcessId);
            if (string.Equals(executable, ProcessExecutable.GetPath(process), StringComparison.Ordinal))
            {
                return null;
            }
        }
        throw new InvalidDataException("The active client does not match the requested executable.", conflict);
    }
}
