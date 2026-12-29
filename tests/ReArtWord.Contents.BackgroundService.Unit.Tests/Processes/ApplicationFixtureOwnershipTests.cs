using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Processes;

/// <summary>試験アプリの起動順序や試験の中断時点に依存せず、専用の実体だけを回収します。</summary>
public sealed class ApplicationFixtureOwnershipTests
{
    /// <summary>先発が設定を読み取っている間でも、後継ごとに引数を保ったまま起動できます。</summary>
    /// <returns>設定が変わらず、後継だけが解放の合図を待つことの確認です。</returns>
    [Fact]
    public async Task SuccessorsDoNotRewriteTheOriginalSettingsAsync()
    {
        using ApplicationProcessFixture app = new(exitCode: 17, withArguments: true);
        string settings = Path.Combine(app.Root, "application-fixture.json");
        string before = await File.ReadAllTextAsync(settings);
        using FileStream reading = new(settings, FileMode.Open, FileAccess.Read, FileShare.Read);
        Process first = app.StartSuccessor();
        Process second = app.StartSuccessor(changed: true);
        await ManualSafetyFixture.WaitAsync(() => app.Starts().Length == 2);
        Assert.Equal(before, await File.ReadAllTextAsync(settings));
        string[][] starts = app.Starts();
        Assert.Contains(starts, entry => entry.Skip(2).SequenceEqual(app.Definition.Arguments));
        Assert.Contains(starts, entry => entry.Skip(2).SequenceEqual(app.Definition.Arguments.Append("--different-generation")));
        Assert.False(first.HasExited);
        Assert.False(second.HasExited);
        app.Release();
        await ManualSafetyFixture.WaitAsync(() => first.HasExited && second.HasExited);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
    }

    /// <summary>起動の応答も記録も届かないまま中断しても、同名の別配置には介入しません。</summary>
    /// <returns>専用の子の実終了と元の例外を確認します。</returns>
    [Fact]
    public async Task UnpublishedChildIsCollectedWithoutStoppingAnotherCopyAsync()
    {
        string otherRoot = Directory.CreateTempSubdirectory("other-application-").FullName;
        string? root = null;
        Process? owned = null;
        Process? other = null;
        IOException interrupted = new("fixture interrupted");
        try
        {
            Exception? failure = await Record.ExceptionAsync(() => ApplicationProcessFixture.RunAsync(InterruptAsync, delayMilliseconds: -1));
            Assert.Same(interrupted, failure);
            Assert.True(owned!.HasExited);
            Assert.False(other!.HasExited);
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            await TestProcessCleanup.StopAsync(owned, other);
            TestProcessDirectory.Delete(otherRoot);
        }

        async Task InterruptAsync(ApplicationProcessFixture app)
        {
            root = app.Root;
            foreach (string file in Directory.GetFiles(root))
            {
                File.Copy(file, Path.Combine(otherRoot, Path.GetFileName(file)));
            }
            string path = app.Definition.ExecutablePath;
            owned = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true });
            other = Process.Start(new ProcessStartInfo(Path.Combine(otherRoot, Path.GetFileName(path))) { UseShellExecute = false, CreateNoWindow = true });
            await ManualSafetyFixture.WaitAsync(() => Directory.GetFiles(root, "*.started").Length == 1 && Directory.GetFiles(otherRoot, "*.started").Length == 1).ConfigureAwait(true);

            // 子が設定を読み終えた後、親が起動記録を一度も取得できていない状態を再現します。
            string marker = Assert.Single(Directory.GetFiles(root, "*.started"));
            File.Move(marker, marker + ".tmp");
            throw interrupted;
        }
    }

    /// <summary>ファイルの占有で回収にも失敗したとき、元の例外を削除例外で隠しません。</summary>
    /// <returns>試験と回収の失敗を別々に報告することの確認です。</returns>
    [WindowsFact]
    public async Task CleanupFailurePreservesOriginalFailureAsync()
    {
        InvalidOperationException interrupted = new("test interrupted");
        FileStream? held = null;
        string? root = null;
        try
        {
            AggregateException failure = await Assert.ThrowsAsync<AggregateException>(() => ApplicationProcessFixture.RunAsync(app =>
            {
                root = app.Root;
                held = new FileStream(Path.Combine(root, "held"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return Task.FromException(interrupted);
            }, delayMilliseconds: 0)).ConfigureAwait(true);

            Assert.Collection(failure.InnerExceptions, error => Assert.Same(interrupted, error),
                error => Assert.IsAssignableFrom<IOException>(Assert.IsType<IOException>(error).InnerException));
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync().ConfigureAwait(true);
            }
            if (root is not null && Directory.Exists(root))
            {
                TestProcessDirectory.Delete(root);
            }
        }
    }
}
