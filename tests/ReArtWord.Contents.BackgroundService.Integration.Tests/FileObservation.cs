using ReArtWord.Contents.BackgroundService.Tests.Shared;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>空の出力先への一回の追記を、書込みを妨げずに観測します。</summary>
internal static class FileObservation
{
    /// <summary>追記が始まるまではファイルを開かず、書込み中の共有違反は次の確認へ持ち越します。</summary>
    /// <returns>追記された内容。未作成、空、または書込み中の場合はnullです。</returns>
    internal static async Task<string?> ReadFirstAppendAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // 空のうちに開くと書き手の排他オープンを妨げます。長さが正になっても、
            // Flush からハンドルを閉じるまでの間はまだ読み取れません。
            if (new FileInfo(path).Length == 0)
            {
                return null;
            }
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException && !Directory.Exists(path))
        {
            return null;
        }
        catch (IOException exception) when (PublishedFixtureFile.IsSharingViolation(exception))
        {
            return null;
        }
    }
}
