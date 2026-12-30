using System.Runtime.Versioning;
using System.Security.Cryptography;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Local;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Local;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>Linux の直接起動で、停止前の候補検査と入れ替え後の復元を確認します。</summary>
[SupportedOSPlatform("linux")]
public sealed class UnixUpdateExecutableTests
{
    /// <summary>転送前のファイルが実行可能でも、宣言から実行属性が抜けた候補では旧版を止めません。</summary>
    /// <returns>配置、起動回、再照会結果の確認です。</returns>
    [LinuxFact]
    public async Task MissingDeclarationLeavesTheOriginalRunningAsync()
    {
        using UpdateTestScope scope = new();
        LocalUpdateJob job = await PrepareAsync(scope).ConfigureAwait(true);
        ReleaseManifest manifest = WithEntry(job.Manifest, entry => entry with { Executable = false });
        await AssertRejectedAsync(scope, job with { Manifest = manifest }).ConfigureAwait(true);
    }

    /// <summary>マニフェストとハッシュが正しくても、配置後に実行権限を失った候補は使いません。</summary>
    /// <returns>既存の候補の再検査と、実行権限を補わないことの確認です。</returns>
    [LinuxFact]
    public async Task ReusedCandidateIsCheckedOnDiskAsync()
    {
        using UpdateTestScope scope = new();
        LocalUpdateJob job = await PrepareAsync(scope).ConfigureAwait(true);
        UpdateLayout layout = new(scope.Options, job.OperationId);
        await ReleaseVerifier.CopyAsync(job.Manifest, job.PayloadRoot, layout.CandidateRoot).ConfigureAwait(true);
        string entry = Path.Combine(layout.CandidateRoot, job.Manifest.EntryPoint);
        File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await AssertRejectedAsync(scope, job).ConfigureAwait(true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(entry));
    }

    /// <summary>実行属性があっても OS が実行形式を拒否したときは、元の配置に戻して稼働まで確認します。</summary>
    /// <returns>旧版の新しい起動回と更新の一回性の確認です。</returns>
    [LinuxFact]
    public async Task InvalidExecutableRestoresVerifiedBackupAsync()
    {
        using UpdateTestScope scope = new();
        LocalUpdateJob job = await PrepareAsync(scope).ConfigureAwait(true);
        byte[] invalid = "not an executable"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(job.PayloadRoot, job.Manifest.EntryPoint), invalid).ConfigureAwait(true);
        ReleaseManifest manifest = WithEntry(job.Manifest, entry => entry with { Size = invalid.Length, Sha256 = Convert.ToHexString(SHA256.HashData(invalid)) });
        job = job with { Manifest = manifest };
        UpdatePeerResult result = await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true);
        Assert.Equal(EOutcome.Failed, result.Outcome);
        Assert.Equal("update.failedOldReleaseRestored", result.Reason);
        Assert.Equal("v1", result.ReleaseId);
        Assert.NotEqual(job.PreviousInstanceId, result.InstanceId);
        Assert.Equal(result, await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true));
        Assert.Equal(result.InstanceId, (await scope.HealthAsync().ConfigureAwait(true)).GetProperty("instanceId").GetGuid());
        Assert.Equal("v1", (await LocalUpdateExecutor.ReadManifestAsync(scope.Options.InstallationRoot!).ConfigureAwait(true)).ReleaseId);
    }

    /// <summary>実行可能な候補は通常どおり 1 回だけ起動します。</summary>
    /// <returns>新旧プロセスの入れ替えと新しい版の確認です。</returns>
    [LinuxFact]
    public async Task ExecutableCandidateReplacesTheOriginalAsync()
    {
        using UpdateTestScope scope = new();
        LocalUpdateJob job = await PrepareAsync(scope).ConfigureAwait(true);
        UpdatePeerResult result = await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, result.Outcome);
        Assert.False(ProcessOs.IsRunning(job.PreviousProcess));
        Assert.NotEqual(job.PreviousInstanceId, result.InstanceId);
        Assert.Equal(result, await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true));
        Assert.Equal("v2", (await scope.HealthAsync().ConfigureAwait(true)).GetProperty("buildVersion").GetString());
    }

    /// <summary>拒否した操作は再実行せず、元の PID と起動回を保ちます。</summary>
    /// <returns>変更されなかったプロセスと配置の確認です。</returns>
    private static async Task AssertRejectedAsync(UpdateTestScope scope, LocalUpdateJob job)
    {
        UpdatePeerResult result = await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, result.Outcome);
        Assert.Equal("update.entryPointNotExecutable", result.Reason);
        Assert.Equal(result, await LocalUpdateExecutor.ExecuteAsync(job).ConfigureAwait(true));
        Assert.True(ProcessOs.IsRunning(job.PreviousProcess));
        Assert.Equal(job.PreviousInstanceId, (await scope.HealthAsync().ConfigureAwait(true)).GetProperty("instanceId").GetGuid());
        Assert.Equal("v1", (await LocalUpdateExecutor.ReadManifestAsync(scope.Options.InstallationRoot!).ConfigureAwait(true)).ReleaseId);
        Assert.False(Directory.Exists(new UpdateLayout(scope.Options, job.OperationId).BackupPath));
    }

    /// <summary>通常の DLL 起動とは別に、旧版と新版の両方を直接起動するジョブを作ります。</summary>
    /// <returns>稼働中の実体に結び付いた更新ジョブです。</returns>
    private static async Task<LocalUpdateJob> PrepareAsync(UpdateTestScope scope)
    {
        (ReleaseManifest old, string installed) = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        (ReleaseManifest next, string payload) = await scope.PackageAsync("v2", true).ConfigureAwait(true);
        string app = Path.GetFileNameWithoutExtension(old.EntryPoint);
        old = WithEntry(old with { EntryPoint = app }, entry => entry with { Executable = true });
        next = WithEntry(next with { EntryPoint = app }, entry => entry with { Executable = true });
        (Guid instance, ProcessIdentity process) = await scope.StartOriginalAsync(old, installed).ConfigureAwait(true);
        return scope.Job(next, payload, instance, process) with { LauncherExecutablePath = null };
    }

    /// <summary>対象の実行ファイルだけを変え、他のファイルの宣言を保ちます。</summary>
    /// <returns>変更後のマニフェストです。</returns>
    private static ReleaseManifest WithEntry(ReleaseManifest manifest, Func<ReleaseFile, ReleaseFile> change)
    {
        ReleaseFile entry = Assert.Single(manifest.Files, file => string.Equals(file.Path, manifest.EntryPoint, StringComparison.Ordinal));
        return manifest with { Files = [.. manifest.Files.Except([entry]), change(entry)] };
    }
}
