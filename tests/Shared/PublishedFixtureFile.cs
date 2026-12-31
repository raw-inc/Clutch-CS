namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>試験用プロセスが公開する記録の読み取りと共有違反の判定をまとめます。</summary>
internal static class PublishedFixtureFile
{
    /// <summary>書き手の排他が解けるまで、読み取り側で待ち直せるかを判定します。</summary>
    /// <returns>実行中の OS で共有違反またはロック競合を示す場合だけ true です。</returns>
    internal static bool IsSharingViolation(IOException error)
    {
        if (OperatingSystem.IsWindows())
        {
            return (error.HResult & 0xffff) is 32 or 33;
        }

        // Linux の .NET では FileShare.None と競合すると errno の EAGAIN がそのまま返ります。
        // Windows のエラー番号を Linux にも適用すると、無関係な入出力障害まで待機扱いになります。
        return OperatingSystem.IsLinux() && error.HResult == 11;
    }

    /// <summary>末尾の空の引数を含め、記録した各行を読み取ります。</summary>
    /// <returns>公開済みファイルの全行です。</returns>
    internal static string[] ReadAllLines(string path)
    {
        using StreamReader reader = OpenText(path);
        List<string> lines = [];
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }
        return [.. lines];
    }

    /// <summary>公開済みのPIDやウィンドウ情報を読み取ります。</summary>
    /// <returns>記録の本文です。</returns>
    internal static async Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default)
    {
        using StreamReader reader = OpenText(path);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>書込みは共有せず、公開時のリネームとは競合させません。</summary>
    /// <returns>呼出側で破棄する読取り専用ストリームです。</returns>
    private static StreamReader OpenText(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read | FileShare.Delete,
    });
}
