using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>更新前の試験プロセスの終了と、通知待ち・照合失敗を分けて確認します。</summary>
public sealed class UpdateFixtureStartupTests
{
    /// <summary>通知する前に終了した場合は、探索の時間切れではなく終了コードを返します。</summary>
    /// <returns>実プロセスが返した終了コードの確認です。</returns>
    [Fact]
    public async Task EarlyExitReportsTheChildExitCodeAsync()
    {
        using UpdateTestScope scope = new() { StartupScenario = "exit" };
        (ReleaseManifest manifest, string payload) = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.StartOriginalAsync(manifest, payload));
        Assert.Contains("exitCode=42", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>通知と応答の起動回が一致しても、PID が違えば所有プロセスとはみなしません。</summary>
    /// <returns>別の PID を報告した応答の拒否です。</returns>
    [Fact]
    public async Task RejectsHealthFromAnotherProcessAsync()
    {
        using UpdateTestScope scope = new() { StartupScenario = "wrong-process" };
        (ReleaseManifest manifest, string payload) = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => scope.StartOriginalAsync(manifest, payload));
    }

    /// <summary>初回の通知を保留し、起動期限と呼び出し側の取り消しを区別します。</summary>
    /// <returns>保留中のプロセスの回収と終了理由の確認です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithheldAnnouncementPreservesTheCancellationReasonAsync(bool cancel)
    {
        using CancellationTokenSource caller = new();
        TimeSpan timeout = TimeSpan.Zero;
        if (cancel)
        {
            timeout = TimeSpan.FromMilliseconds(new Contracts.Updates.UpdatesOptions().StartTimeoutMilliseconds);
        }
        using UpdateTestScope scope = new() { StartupScenario = "hold", StartupTimeout = timeout };
        (ReleaseManifest manifest, string payload) = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        Task<(Guid Instance, ProcessIdentity Process)> pending = scope.StartOriginalAsync(manifest, payload, caller.Token);
        if (cancel)
        {
            await WaitForRecordAsync(scope, pending).ConfigureAwait(true);
            await caller.CancelAsync().ConfigureAwait(true);
            OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(caller.Token, failure.CancellationToken);
        }
        else
        {
            TimeoutException failure = await Assert.ThrowsAsync<TimeoutException>(() => pending);
            Assert.Contains("health=未照会", failure.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>起動記録だけでは成功にせず、通知の開始後に同じ子の稼働を確認します。</summary>
    /// <returns>遅れて通知した実体の確認です。</returns>
    [Fact]
    public async Task DelayedAnnouncementConfirmsTheOriginalChildAsync()
    {
        using UpdateTestScope scope = new() { StartupScenario = "hold" };
        (ReleaseManifest manifest, string payload) = await scope.PackageAsync("v1", true).ConfigureAwait(true);
        Task<(Guid Instance, ProcessIdentity Process)> pending = scope.StartOriginalAsync(manifest, payload);
        await WaitForRecordAsync(scope, pending).ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(scope.Root, "announce"), "").ConfigureAwait(true);
        (Guid instance, ProcessIdentity process) = await pending.ConfigureAwait(true);
        Assert.NotEqual(Guid.Empty, instance);
        Assert.True(ProcessOs.IsRunning(process));
    }

    /// <summary>子の記録が確定するか、起動処理が先に失敗するまで待ちます。</summary>
    /// <returns>通知を開始する前の起動記録の確認です。</returns>
    private static async Task WaitForRecordAsync(UpdateTestScope scope, Task pending)
    {
        string records = Path.Combine(scope.Root, "fixture-processes");
        const string pattern = "*.json";
        while (!Directory.Exists(records) || !Directory.EnumerateFiles(records, pattern).Any())
        {
            if (pending.IsCompleted)
            {
                await pending.ConfigureAwait(true);
                Assert.Fail("起動記録が確定する前に稼働確認が完了しました。");
            }
            await Task.Delay(20).ConfigureAwait(true);
        }
        Assert.False(pending.IsCompleted);
    }
}
