using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>更新試験ごとに専用の配置を作り、成功した試験の配布物とバックアップを回収します。</summary>
internal static class UpdateTestWorkspace
{
    /// <summary>試験本体とその await using による終了処理が完了するまで、配置を保持します。</summary>
    /// <returns>試験と、成功時の配置削除が完了するまでの処理です。</returns>
    internal static async Task RunAsync(Func<string, Task> test)
    {
        string parent = Path.GetFullPath("../../../../../.work/integration", AppContext.BaseDirectory);
        string name = "update-" + Guid.NewGuid().ToString("N");
        string root = InstallationFiles.Root(Path.Combine(parent, name));
        if (Path.Exists(root))
        {
            throw new IOException("The update test folder already exists: " + root);
        }
        Directory.CreateDirectory(root);
        string marker = Path.Combine(root, ".owner-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(marker, []).ConfigureAwait(false);

        // 失敗時にはログと更新結果を調べられるよう、finally では削除しません。
        await test(root).ConfigureAwait(false);

        // 実行中に同名の別のフォルダーに置き換わっていた場合は削除しません。
        if (!File.Exists(marker))
        {
            throw new IOException("The update test folder lost its ownership marker: " + root);
        }
        await InstallationFiles.DeleteDirectoryAsync(parent, name, CancellationToken.None).ConfigureAwait(false);
    }
}
