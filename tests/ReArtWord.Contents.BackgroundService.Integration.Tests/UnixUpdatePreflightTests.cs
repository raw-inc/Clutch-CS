using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Local;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実行できない更新を受けても、現在の Core と ClientHost を終了させません。</summary>
[SupportedOSPlatform("linux")]
public sealed class UnixUpdatePreflightTests
{
    /// <summary>転送は完了しても、実行属性が欠けていればクラスタの停止前に更新を断ります。</summary>
    /// <returns>実際の TCP 転送、準備結果と旧プロセスの確認です。</returns>
    [LinuxFact]
    public Task TcpUpdateRejectsMissingExecutableBeforeClusterStopAsync()
        => UpdateTestWorkspace.RunAsync(async root =>
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
            string payload = Path.Combine(root, "release");
            ReleaseManifest old = await RollingUpdatePeer.PackageAsync(payload, timeout.Token).ConfigureAwait(true);
            ReleaseFile entry = Assert.Single(old.Files, file => string.Equals(file.Path, old.EntryPoint, StringComparison.Ordinal));
            ReleaseFile[] rest = [.. old.Files.Except([entry])];
            old = old with { Files = [.. rest, entry with { Executable = true }] };
            ReleaseManifest invalid = old with { ReleaseId = "new", Files = [.. rest, entry with { Executable = false }] };
            string cluster = Guid.NewGuid().ToString("N");
            const string target = "tcp-target";
            RollingUpdatePeer peer = new(root, cluster, target, CorePeer.AvailablePort(), payload, old, true);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
            Guid previous = await peer.StartAsync(timeout.Token).ConfigureAwait(true);
            JsonElement before = await peer.HealthAsync(timeout.Token).ConfigureAwait(true);
            ClusterUpdateRequest request = new(Guid.NewGuid(), invalid, payload, [target], EUpdateFailurePolicy.RollbackSuccessful);
            ClusterUpdateJob job = new(request, new Dictionary<string, Guid>(StringComparer.Ordinal) { [target] = previous },
                peer.Binding, cluster, Path.Combine(root, "operations.json"), "json", "installer");
            UdpUpdatePeerTransport transport = new(job);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable connection = transport.ConfigureAwait(true);
            ClusterUpdateStatus status = await new ClusterUpdateCoordinator(new JsonFileRepository(job.RepositoryPath), transport).ExecuteAsync(request, timeout.Token).ConfigureAwait(true);
            Assert.Equal(EOutcome.NotExecuted, status.Outcome);
            Assert.Equal("update.preparationFailed", status.Reason);
            Assert.Equal("update.entryPointNotExecutable", Assert.Single(status.Peers).Reason);
            string operation = Path.Combine(root, cluster, target, "staging", "operations", request.OperationId.ToString("N"));
            Assert.True(File.Exists(Path.Combine(operation, "stream-reserved")));
            JsonElement after = await peer.HealthAsync(timeout.Token).ConfigureAwait(true);
            Assert.True(after.GetProperty("ready").GetBoolean());
            Assert.Equal(previous, after.GetProperty("instanceId").GetGuid());
            Assert.Equal(ProcessIdentityReader.FromHealth(before), ProcessIdentityReader.FromHealth(after));
        });

    /// <summary>ClientHost は、内容が一致していても実行できない候補では終了を要求しません。</summary>
    /// <returns>実際の Updater の拒否理由と旧版の稼働確認です。</returns>
    [LinuxFact]
    public Task ClientUpdaterRejectsLostPermissionsBeforeRequestingExitAsync()
        => UpdateTestWorkspace.RunAsync(async root =>
        {
            ClientUpdateInstallation scope = new(root);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = scope.ConfigureAwait(true);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
            await scope.InitializeAsync(timeout.Token).ConfigureAwait(true);
            ClientUpdateHealth before = await scope.HealthAsync(timeout.Token).ConfigureAwait(true);
            ClientUpdateJob job = await scope.PrepareAsync(scope.Manifest, cancellationToken: timeout.Token).ConfigureAwait(true);
            ClientUpdateFiles files = new(job);
            File.SetUnixFileMode(Path.Combine(files.Candidate, job.Manifest.EntryPoint), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Process updater = scope.StartUpdater(job);
            await ProcessCompletion.WaitAsync(updater, timeout.Token).ConfigureAwait(true);
            ClientUpdateProgress result = (await ClientUpdateFiles.ReadAsync(scope.State, job.OperationId, timeout.Token).ConfigureAwait(true))!;
            Assert.Equal("Failed", result.State);
            Assert.Equal(EOutcome.NotExecuted, result.Outcome);
            Assert.Contains("not executable", result.Reason, StringComparison.Ordinal);
            Assert.False(Directory.Exists(files.Backup));
            Assert.Equal(before.Process, (await scope.HealthAsync(timeout.Token).ConfigureAwait(true)).Process);
            Assert.Equal("old", (await LocalUpdateExecutor.ReadManifestAsync(scope.Installed, timeout.Token).ConfigureAwait(true)).ReleaseId);
        });
}
