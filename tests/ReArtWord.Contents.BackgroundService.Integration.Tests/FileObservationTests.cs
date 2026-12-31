using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>一回だけ追記する試験の観測が、出力前のファイルを占有しないことを確認します。</summary>
public sealed class FileObservationTests
{
    /// <summary>未作成と空の状態は未完了とし、排他書込みの終了後に本文を読みます。</summary>
    /// <returns>作成前から追記完了までの確認です。</returns>
    [Fact]
    public async Task ReadsOnlyAfterFirstAppendAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), "clutch-observation-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            Assert.Null(await FileObservation.ReadFirstAppendAsync(path).ConfigureAwait(true));
            await File.WriteAllTextAsync(path, string.Empty).ConfigureAwait(true);
            Assert.Null(await FileObservation.ReadFirstAppendAsync(path).ConfigureAwait(true));
            using (FileStream writer = new(path, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                Assert.Null(await FileObservation.ReadFirstAppendAsync(path).ConfigureAwait(true));
                writer.Write("tick\n"u8);
                await writer.FlushAsync().ConfigureAwait(true);
                Assert.NotEqual(0, writer.Length);
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                {
                    Assert.Null(await FileObservation.ReadFirstAppendAsync(path).ConfigureAwait(true));
                }
            }
            Assert.Equal("tick\n", await FileObservation.ReadFirstAppendAsync(path).ConfigureAwait(true));
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync().ConfigureAwait(true);
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileObservation.ReadFirstAppendAsync(path, cancelled.Token)).ConfigureAwait(true);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>別の OS のエラー番号やディスク障害を共有違反として扱いません。</summary>
    [Fact]
    public void OnlyPlatformSharingErrorsCanBeRetried()
    {
        Assert.Equal(OperatingSystem.IsLinux(), PublishedFixtureFile.IsSharingViolation(new IOException("EAGAIN", 11)));
        Assert.Equal(OperatingSystem.IsWindows(), PublishedFixtureFile.IsSharingViolation(new IOException("sharing", unchecked((int)0x80070020))));
        Assert.Equal(OperatingSystem.IsWindows(), PublishedFixtureFile.IsSharingViolation(new IOException("lock", unchecked((int)0x80070021))));
        Assert.False(PublishedFixtureFile.IsSharingViolation(new IOException("I/O error", 5)));
    }

    /// <summary>出力先にファイルではなくディレクトリがある場合は、待機を続けず原因を通知します。</summary>
    /// <returns>実行結果の未到着と、誤った出力先の区別です。</returns>
    [Fact]
    public async Task InvalidOutputIsNotReportedAsPendingAsync()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            _ = await Assert.ThrowsAnyAsync<IOException>(() => FileObservation.ReadFirstAppendAsync(directory.FullName)).ConfigureAwait(true);
        }
        finally
        {
            directory.Delete();
        }
    }
}
