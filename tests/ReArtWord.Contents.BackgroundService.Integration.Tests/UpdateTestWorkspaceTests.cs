using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>更新試験の成否と所有範囲に応じた一時配置の後始末を確認します。</summary>
public sealed class UpdateTestWorkspaceTests
{
    /// <summary>更新後のファイルを閉じてから配置を回収し、並行する別の配置は残します。</summary>
    /// <returns>二つの試験が順に終了したときの配置確認です。</returns>
    [Fact]
    public async Task RemovesOnlyCompletedWorkspaceAsync()
    {
        string? first = null;
        string? second = null;
        await UpdateTestWorkspace.RunAsync(async outer =>
        {
            first = outer;
            string backup = Path.Combine(outer, "backup");
            Directory.CreateDirectory(backup);
            using FileStream retained = File.Create(Path.Combine(backup, "client.exe"));
            await UpdateTestWorkspace.RunAsync(inner =>
            {
                second = inner;
                using FileStream payload = File.Create(Path.Combine(inner, "core.exe"));
                Assert.True(Directory.Exists(outer));
                return Task.CompletedTask;
            }).ConfigureAwait(true);
            Assert.NotNull(second);
            Assert.False(Directory.Exists(second));
            Assert.True(File.Exists(retained.Name));
        }).ConfigureAwait(true);
        Assert.NotNull(first);
        Assert.False(Directory.Exists(first));
    }

    /// <summary>配布物に別の配置へのリンクが残っていても、リンク先には触れません。</summary>
    /// <returns>削除の拒否とリンク先の内容を確認します。</returns>
    [Fact]
    public async Task RejectsLinkedDirectoryBeforeDeletingFilesAsync()
    {
        await UpdateTestWorkspace.RunAsync(async outer =>
        {
            string retained = Path.Combine(outer, "other.txt");
            await File.WriteAllTextAsync(retained, "retained").ConfigureAwait(true);
            string? link = null;
            try
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => UpdateTestWorkspace.RunAsync(async inner =>
                {
                    link = Path.Combine(inner, "linked");
                    await TestDirectoryLink.CreateAsync(link, outer).ConfigureAwait(true);
                })).ConfigureAwait(true);
                Assert.NotNull(link);
                Assert.True(Directory.Exists(link));
                Assert.Equal("retained", await File.ReadAllTextAsync(retained).ConfigureAwait(true));
            }
            finally
            {
                if (link is not null && Directory.Exists(link))
                {
                    Directory.Delete(link);
                    DirectoryInfo parent = Directory.GetParent(link)!;
                    await InstallationFiles.DeleteDirectoryAsync(parent.Parent!.FullName, parent.Name).ConfigureAwait(true);
                }
            }
        }).ConfigureAwait(true);
    }

    /// <summary>初期化や終了に失敗した場合も、元の例外と診断ファイルを残します。</summary>
    /// <returns>失敗時の診断と、所有を確認できなくなった配置の保持を確認します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesDiagnosticsOrReplacementDirectoryAsync(bool replace)
    {
        string? root = null;
        string? moved = null;
        IOException failure = new("Fixture failed.");
        try
        {
            IOException error = await Assert.ThrowsAsync<IOException>(() => UpdateTestWorkspace.RunAsync(async path =>
            {
                root = path;
                if (replace)
                {
                    string destination = path + "-original";
                    Directory.Move(path, destination);
                    moved = destination;
                    Directory.CreateDirectory(path);
                }
                await File.WriteAllTextAsync(Path.Combine(path, "diagnostic.txt"), "retained").ConfigureAwait(true);
                if (!replace)
                {
                    throw failure;
                }
            })).ConfigureAwait(true);
            if (!replace)
            {
                Assert.Same(failure, error);
            }
            Assert.NotNull(root);
            Assert.Equal("retained", await File.ReadAllTextAsync(Path.Combine(root, "diagnostic.txt")).ConfigureAwait(true));
        }
        finally
        {
            if (root is not null && Directory.Exists(root))
            {
                await InstallationFiles.DeleteDirectoryAsync(Path.GetDirectoryName(root)!, Path.GetFileName(root)).ConfigureAwait(true);
            }
            if (moved is not null && Directory.Exists(moved))
            {
                await InstallationFiles.DeleteDirectoryAsync(Path.GetDirectoryName(moved)!, Path.GetFileName(moved)).ConfigureAwait(true);
            }
        }
    }
}
