using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>起動先のアカウントのホームと PATH を使い、シェルを経由せず実行先を解決します。</summary>
internal static class TerminalPaths
{
    /// <summary>相対指定は接続元やサービスの作業場所を基準にしません。</summary>
    /// <returns>絶対パスに解決した実行ファイルと作業場所です。</returns>
    internal static (string File, string Directory) Resolve(TerminalApplication app, string home, string? path)
    {
        string directory = Path.GetFullPath(app.Cwd ?? home, home);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException();
        }
        string file = app.Executable;
        if (OperatingSystem.IsWindows() && !Path.HasExtension(file))
        {
            file += ".exe";
        }
        if (Path.IsPathRooted(file) || file.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) || file.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return (Path.GetFullPath(file, directory), directory);
        }
        foreach (string component in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string folder = component.Trim('"');
            if (!Path.IsPathFullyQualified(folder))
            {
                continue;
            }
            string candidate = Path.Combine(folder, file);
            if (File.Exists(candidate))
            {
                return (candidate, directory);
            }
        }
        throw new FileNotFoundException();
    }

    /// <summary>通常起動の既定ディレクトリです。</summary>
    /// <returns>実行アカウントのホームです。</returns>
    internal static string Home()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Directory.Exists(home) ? home
                                      : AppContext.BaseDirectory;
    }
}
