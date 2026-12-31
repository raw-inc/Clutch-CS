using System.Security.Cryptography;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>更新試験に使うアプリケーションのビルド出力を選びます。</summary>
internal static class TestApplicationOutput
{
    /// <summary>同じアプリの別ビルドを除き、元のディレクトリ構成を保ちます。</summary>
    /// <returns>試験用の配布元に含めるファイルです。</returns>
    internal static IEnumerable<string> EnumerateFiles(string source, string assemblyName)
    {
        foreach (string file in Directory.EnumerateFiles(source))
        {
            yield return file;
        }
        string configuration = assemblyName + ".runtimeconfig.json";
        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            if (File.Exists(Path.Combine(directory, configuration)))
            {
                continue;
            }

            // RIDを指定しないビルドでは、アーキテクチャ共通のDLLが runtimes/win などに配置されます。
            // .deps.json の参照先を残し、.NET ホストが実行時に選べるようにします。
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                yield return file;
            }
        }
    }

    /// <summary>更新先で作り直すファイルにも、配布元で必要だった実行属性を引き継ぎます。</summary>
    /// <param name="root">試験用に組み立てた配布元です。</param>
    /// <param name="executable">直接起動するファイルです。dotnet に DLL を渡す場合は null を指定します。</param>
    /// <param name="cancellationToken">ハッシュ計算の取り消しに使います。</param>
    /// <returns>実際に転送するファイルの一覧です。</returns>
    internal static async Task<IReadOnlyList<ReleaseFile>> ReleaseFilesAsync(string root, string? executable, CancellationToken cancellationToken = default)
    {
        List<ReleaseFile> files = [];
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

            // New-ReleaseManifest.ps1 と同じく、起動ファイルのほか、Unix では同梱した補助プログラムも対象です。
            bool runnable = string.Equals(relative, executable, StringComparison.Ordinal)
                || !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0;
            using FileStream stream = File.OpenRead(path);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            files.Add(new(relative, stream.Length, hash, runnable));
        }
        if (executable is not null)
        {
            ReleaseFile entry = Assert.Single(files, file => string.Equals(file.Path, executable, StringComparison.Ordinal));
            Assert.True(entry.Executable, $"起動ファイルに実行属性がありません。{executable}");
        }
        return files;
    }
}
