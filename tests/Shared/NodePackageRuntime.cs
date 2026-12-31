namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>単体・結合試験が同じ Node.js と、明示した場合は同じ npm CLI を使うようにします。</summary>
internal static class NodePackageRuntime
{
    /// <summary>試験用の指定がなければ、結合試験は開発環境の Node.js を使います。</summary>
    /// <returns>リンクを含む指定時の絶対パスです。</returns>
    internal static string NodePath()
    {
        string? configured = ConfiguredFile("CONTENTS_TEST_NODE");
        if (configured is not null)
        {
            return configured;
        }
        string file = OperatingSystem.IsWindows() ? "node.exe"
                                                  : "node";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, file)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("CONTENTS_TEST_NODE に Node.js 24 以降の実行ファイルを指定してください。");
    }

    // 未指定なら製品の探索手順を検証します。PATH から npm を選ぶと別の Node.js の配布物が混ざります。
    internal static string? NpmPath => ConfiguredFile("CONTENTS_TEST_NPM_CLI");

    /// <summary>明示したパスに問題がある場合は、別の実行環境へ切り替えずに試験を止めます。</summary>
    /// <returns>指定したファイルの絶対パス、または未指定なら null です。</returns>
    private static string? ConfiguredFile(string variable)
    {
        string? path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || File.ResolveLinkTarget(path, returnFinalTarget: true) is { Exists: false })
        {
            throw new FileNotFoundException($"{variable} に実在するファイルの絶対パスを指定してください。", path);
        }
        return Path.GetFullPath(path);
    }
}
