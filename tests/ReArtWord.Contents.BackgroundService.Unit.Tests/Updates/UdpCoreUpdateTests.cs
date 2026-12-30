using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Local;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Health;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Local;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;
using Xunit;
using ReArtWord.Contents.BackgroundService.Tests.Shared;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>HTTPなしの二つの実Coreを独立Updaterが最後まで更新します。</summary>
public sealed class UdpCoreUpdateTests
{
    /// <summary>直接起動するファイルと実行属性のある補助プログラムだけを実行可能として配布します。</summary>
    /// <returns>DLL をランチャー経由で起動する場合との違いを確認します。</returns>
    [Fact]
    public async Task ReleaseFilesKeepExecutableHelpersWithoutPromotingDataAsync()
    {
        using Media.MediaTestFiles files = new();
        const string app = "app";
        const string library = "app.dll";
        string helper = Path.Combine(files.Root, "worker");
        await File.WriteAllTextAsync(Path.Combine(files.Root, app), "app").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(files.Root, library), "data").ConfigureAwait(true);
        await File.WriteAllTextAsync(helper, "helper").ConfigureAwait(true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(helper, File.GetUnixFileMode(helper) | UnixFileMode.UserExecute);
        }
        IReadOnlyList<ReleaseFile> direct = await TestApplicationOutput.ReleaseFilesAsync(files.Root, app).ConfigureAwait(true);
        Assert.True(Assert.Single(direct, file => file.Path is app).Executable);
        Assert.Equal(!OperatingSystem.IsWindows(), Assert.Single(direct, file => file.Path is "worker").Executable);
        Assert.False(Assert.Single(direct, file => file.Path is library).Executable);
        IReadOnlyList<ReleaseFile> managed = await TestApplicationOutput.ReleaseFilesAsync(files.Root, null).ConfigureAwait(true);
        Assert.False(Assert.Single(managed, file => file.Path is library).Executable);
        Assert.False(Assert.Single(managed, file => file.Path is app).Executable);
    }

    /// <summary>入れ子の別SDK出力を除き、実行に必要なruntimeとlocale資産は残します。</summary>
    /// <returns>既存buildディレクトリに依存しない試験用の構成梱包境界です。</returns>
    [Fact]
    public async Task PackageExcludesNestedApplicationOutputAndKeepsRuntimeAssets()
    {
        string root = Path.Combine(Path.GetTempPath(), "contents-update-package-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "source");
        string destination = Path.Combine(root, "package");
        string name = "Clutch-CS.CoreService";
        string native = "runtimes/" + RuntimeInformation.RuntimeIdentifier + "/native/fixture.dat";
        string windows = "runtimes/win/lib/net10.0/System.Diagnostics.EventLog.dll";
        string portable = "runtimes/any/lib/net10.0/fixture.dll";
        string[] paths =
        [
            Executable(name), name + ".deps.json", name + ".runtimeconfig.json",
            "win-x64/" + name + ".deps.json", "win-x64/" + name + ".runtimeconfig.json", "win-x64/duplicate.dll",
            native, windows, portable, "ja/fixture.resources.dll", "assets/" + name + ".deps.json", "assets/keep.dat"
        ];
        try
        {
            foreach (string relative in paths)
            {
                string path = Path.Combine(source, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "fixture asset").ConfigureAwait(true);
            }
            ReleaseManifest manifest = await PackageAsync(source, destination, "fixture").ConfigureAwait(true);
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, Executable(name), StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, native, StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, windows, StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, portable, StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, "ja/fixture.resources.dll", StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, "assets/keep.dat", StringComparison.Ordinal));
            Assert.Contains(manifest.Files, file => string.Equals(file.Path, "assets/" + name + ".deps.json", StringComparison.Ordinal));
            Assert.DoesNotContain(manifest.Files, file => file.Path.StartsWith("win-x64/", StringComparison.Ordinal));
            Assert.False(Directory.Exists(Path.Combine(destination, "win-x64")));
            Assert.True(File.Exists(Path.Combine(destination, native)));
            Assert.True(File.Exists(Path.Combine(destination, windows)));
            Assert.True(File.Exists(Path.Combine(destination, portable)));
            Assert.True(File.Exists(Path.Combine(destination, "ja/fixture.resources.dll")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>探索一回の期限と試験全体のキャンセルを区別し、稼働確認だけを再観測します。</summary>
    /// <returns>遅れて届く実UDP応答と呼び出し元キャンセルの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthObservationPreservesTheCallerDeadlineAsync(bool cancel)
    {
        using UdpClient reservation = new(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Close();
        string nic = NetworkInterface.GetAllNetworkInterfaces().Single(item => item.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(IPAddress.Loopback))).Id;
        ClientNetworkBinding binding = new(nic, "127.0.0.1", "127.255.255.255", port);
        string cluster = Guid.NewGuid().ToString("N");
        Guid instance = Guid.NewGuid();
        UpdateObserver observer = new(binding, cluster);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable observerLifetime = observer.ConfigureAwait(true);
        UdpTransport target = new(new("target", binding.BindAddress, binding.BroadcastAddress, port, cluster), instance, TimeProvider.System);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable targetLifetime = ((IAsyncDisposable)target).ConfigureAwait(true);
        target.Initialize(nic);
        ProcessIdentity identity = new(1234, DateTimeOffset.UtcNow);
        int inspections = 0;
        int mutations = 0;
        target.Received = async (message, _, token) =>
        {
            string inspect = "inspect";
            if (!string.Equals(message.Kind, inspect, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref mutations);
            }
            Interlocked.Increment(ref inspections);
            ManagementReply reply = new(EOutcome.Succeeded, UpdateObserver.Payload(new { ready = true, instanceId = instance, processId = identity.ProcessId, processStartedAt = identity.StartedAt }));
            ClusterResponse response = new(EOutcome.Succeeded, NodeValue.FromObject(reply));
            await target.SendAsync(WireMessage.Reply(message, "target", instance, JsonSerializer.SerializeToElement(response)), token).ConfigureAwait(false);
        };

        target.Start();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        List<ProcessIdentity> owned = [];
        Task<JsonElement> observation = HealthAsync(observer, "target", owned, null, deadline.Token);
        try
        {
            if (cancel)
            {
                await deadline.CancelAsync().ConfigureAwait(true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observation).ConfigureAwait(true);
                Assert.Empty(owned);
                Assert.Equal(0, inspections);
                Assert.Equal(0, mutations);
                return;
            }

            // 探索一回の上限（10秒）を超えるまで存在通知を止め、更新中の一時的な不在を再現します。
            await Task.Delay(TimeSpan.FromSeconds(11), deadline.Token).ConfigureAwait(true);
            long sequence = 0;
            while (!observation.IsCompleted)
            {
                PeerInfo peer = new("target", instance, "host", binding.BindAddress, port, EPeerStatus.Ready, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                await target.SendAsync(new(Guid.NewGuid(), cluster, "target", instance, "hello", null, null, JsonSerializer.SerializeToElement(new PeerAnnouncement(peer, "digest", "target", null, ++sequence))), deadline.Token).ConfigureAwait(true);
                await Task.Delay(20, deadline.Token).ConfigureAwait(true);
            }
            JsonElement health = await observation.ConfigureAwait(true);
            Assert.Equal(instance, health.GetProperty("instanceId").GetGuid());
            Assert.Equal(identity, Assert.Single(owned));
            Assert.True(0 < inspections);
            Assert.Equal(0, mutations);
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(true);
            await ((Task)observation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    /// <summary>固定対象とRID選択から自身入替・新実体確認までUDPだけで完了します。</summary>
    /// <returns>実プロセスと実UDPの確認完了です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeClusterCompletesThroughObserver(bool bundle)
    {
        string root = Path.Combine(Path.GetTempPath(), "contents-udp-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        string configuration = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        string core = Path.Combine(repository, "src", "ReArtWord.Contents.BackgroundService.CoreService", "bin", configuration, "net11.0");
        string updaterName = "ReArtWord.Contents.BackgroundService.Updater";
        string updaterSource = Path.Combine(repository, "src", updaterName, "bin", configuration, "net11.0");
        string updaterRoot = Path.Combine(root, "updater");
        string updater = Path.Combine(updaterRoot, Executable(updaterName));
        using UdpClient reservation = new(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Close();
        string nic = NetworkInterface.GetAllNetworkInterfaces().Single(item => item.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(IPAddress.Loopback))).Id;
        string clusterId = Guid.NewGuid().ToString("N");
        UpdateObserver observer = new(new(nic, "127.0.0.1", "127.255.255.255", port), clusterId);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = observer.ConfigureAwait(true);
        List<ProcessIdentity> owned = [];
        Dictionary<string, Guid> previous = new(StringComparer.Ordinal);
        using TestProcessHandles handles = new();
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(5));
        try
        {
            // 応答を受け取る前に試験が失敗しても回収できるよう、Updaterも専用配置から起動します。
            await PackageAsync(updaterSource, updaterRoot, "helper", updaterName, deadline.Token).ConfigureAwait(true);
            foreach (string peer in new[] { "update-a", "update-b" })
            {
                string local = Path.Combine(root, peer);
                string installation = Path.Combine(local, "installed");
                Directory.CreateDirectory(local);
                ReleaseManifest old = await PackageAsync(core, installation, "old", cancellationToken: deadline.Token).ConfigureAwait(true);
                await LocalUpdateExecutor.WriteManifestAsync(old, installation, deadline.Token).ConfigureAwait(true);
                string fresh = "false";
                string first = "update-a";
                if (string.Equals(peer, first, StringComparison.Ordinal))
                {
                    fresh = "true";
                }
                string config = $"""
                    [cluster]
                    id = "{clusterId}"
                    peerId = "{peer}"
                    hostId = "{peer}"
                    interfaceId = "{nic}"
                    address = "127.0.0.1"
                    broadcast = "127.255.255.255"
                    port = {port}
                    initialize = {fresh}
                    [storage]
                    directory = "{Path.Combine(local, "state").Replace('\u005c', '/')}"
                    [logs]
                    interfaceId = "{nic}"
                    listenPort = 0
                    [updates]
                    installationRoot = "{installation.Replace('\u005c', '/')}"
                    stagingRoot = "{Path.Combine(local, "staging").Replace('\u005c', '/')}"
                    backupRoot = "{Path.Combine(local, "backups").Replace('\u005c', '/')}"
                    updaterExecutablePath = "{updater.Replace('\u005c', '/')}"
                    interfaceId = "{nic}"
                    stopTimeoutMilliseconds = 10000
                    startTimeoutMilliseconds = 20000
                    """;
                string path = Path.Combine(local, "contents.toml");
                await File.WriteAllTextAsync(path, config, deadline.Token).ConfigureAwait(true);
                ProcessStartInfo start = new(Path.Combine(installation, old.EntryPoint)) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("--config");
                start.ArgumentList.Add(path);
                owned.Add(handles.Own(Process.Start(start)!));
                JsonElement health = await HealthAsync(observer, peer, owned, handles, deadline.Token).ConfigureAwait(true);
                previous.Add(peer, health.GetProperty("instanceId").GetGuid());
            }
            DateTimeOffset stopExpiry = DateTimeOffset.UtcNow.AddSeconds(10);
            Guid stopId = Guid.NewGuid();
            LocalUpdateStopRequest unverifiedStop = new(Guid.NewGuid(), "unverified", stopId, stopExpiry);
            ManagementCommand stop = new(stopId, clusterId, "update-a", previous["update-a"], stopExpiry, "updates.local.stop", UpdateObserver.Payload(unverifiedStop));
            ManagementReply denied = await observer.SendAsync(stop, false, deadline.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, denied.Outcome);
            Assert.False(denied.Value!.Json.GetBoolean());
            JsonElement stillRunning = await HealthAsync(observer, "update-a", owned, handles, deadline.Token).ConfigureAwait(true);
            Assert.Equal(previous["update-a"], stillRunning.GetProperty("instanceId").GetGuid());
            string payload = Path.Combine(root, "update-a", "staging", "bundle", "current");
            ReleaseManifest manifest = await PackageAsync(core, payload, "new", cancellationToken: deadline.Token).ConfigureAwait(true);
            string payloadRoot = payload;
            IReadOnlyList<ReleaseVariant>? variants = null;
            if (bundle)
            {
                payloadRoot = Path.GetDirectoryName(payload)!;
                variants = [new(manifest, "current")];
            }
            ClusterUpdateRequest request = new(Guid.NewGuid(), manifest, payloadRoot, ["update-a", "update-b"], EUpdateFailurePolicy.RollbackSuccessful, PeerTimeoutMilliseconds: 60000, Variants: variants);
            ManagementReply accepted = await observer.SendAsync("update-a", previous["update-a"], "updates.start", UpdateObserver.Payload(request), false, deadline.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.Succeeded, accepted.Outcome);
            ClusterUpdateStatus? result = null;
            while (!deadline.IsCancellationRequested)
            {
                try
                {
                    foreach (string peer in previous.Keys)
                    {
                        await HealthAsync(observer, peer, owned, handles, deadline.Token).ConfigureAwait(true);
                    }
                    Contracts.Cluster.PeerInfo current = await observer.FindAsync("update-a", cancellationToken: deadline.Token).ConfigureAwait(true);
                    ManagementReply status = await observer.SendAsync("update-a", current.InstanceId, "updates.read", UpdateObserver.Payload(request.OperationId), true, deadline.Token).ConfigureAwait(true);
                    result = status.Value?.Json.Deserialize<ClusterUpdateStatus>(ContractJson.Options);
                    if (result?.Completed == true)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
                {
                    // 稼働確認後に担当Coreが再起動しても、更新要求は再送せず同じ操作の結果だけを再照会します。
                }
                await Task.Delay(200, deadline.Token).ConfigureAwait(true);
            }
            Assert.True(result?.Outcome == EOutcome.Succeeded, result?.Reason + " / " + JsonSerializer.Serialize(result?.Peers));
            foreach (string peer in previous.Keys)
            {
                JsonElement health = await HealthAsync(observer, peer, owned, handles, deadline.Token).ConfigureAwait(true);
                Assert.NotEqual(previous[peer], health.GetProperty("instanceId").GetGuid());
                Assert.Equal(JsonValueKind.Null, health.GetProperty("maintenance").ValueKind);
                Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(root, peer, "installed", "release-marker.txt"), deadline.Token).ConfigureAwait(true));
            }
        }
        finally
        {
            // health未取得の新CoreやUpdaterも、専用配置の実行ファイルで所有を確認します。
            try
            {
                await TestProcessCleanup.StopDirectoryAsync(root).ConfigureAwait(true);
            }
            finally
            {
                handles.Dispose();
            }
            for (int attempt = 0; Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, true);
                }
                catch (Exception exception) when (attempt < 19 && exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100).ConfigureAwait(true);
                }
            }
        }
    }

    /// <summary>新実体を含む実稼働確認を観測し、cleanup対象を固定します。</summary>
    /// <returns>readyな実体です。</returns>
    private static async Task<JsonElement> HealthAsync(UpdateObserver observer, string peerId, List<ProcessIdentity> owned, TestProcessHandles? handles, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            PeerInfo peer;
            try
            {
                peer = await observer.FindAsync(peerId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 更新中は探索一回の期限を超えてPeerが不在になり得るため、試験全体の期限内だけ再観測します。
                continue;
            }
            ManagementReply reply = await observer.SendAsync(peerId, peer.InstanceId, "health", null, true, cancellationToken).ConfigureAwait(false);
            if (reply.Value is not null)
            {
                JsonElement health = reply.Value.Json;
                ProcessIdentity identity = ProcessIdentityReader.FromHealth(health);
                owned.Add(identity);
                handles?.Capture(identity);
                string ready = "ready";
                if (health.GetProperty(ready).GetBoolean())
                {
                    return health.Clone();
                }
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>ビルド出力から、更新前後に起動できる試験用の配布元を作ります。</summary>
    /// <returns>コピー後実体のチェックサム一覧です。</returns>
    private static async Task<ReleaseManifest> PackageAsync(string source, string destination, string release, string application = "Clutch-CS.CoreService", CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in TestApplicationOutput.EnumerateFiles(source, application))
        {
            string relative = Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/');
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        await File.WriteAllTextAsync(Path.Combine(destination, "release-marker.txt"), release, cancellationToken).ConfigureAwait(false);
        string entry = Executable(application);
        IReadOnlyList<ReleaseFile> files = await TestApplicationOutput.ReleaseFilesAsync(destination, entry, cancellationToken).ConfigureAwait(false);
        return new(release, RuntimeInformation.RuntimeIdentifier, entry, files, ["old", "new"]);
    }

    /// <summary>対象OSのapphost名を選びます。</summary>
    /// <returns>実行ファイル名です。</returns>
    private static string Executable(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return name + ".exe";
        }
        return name;
    }
}
