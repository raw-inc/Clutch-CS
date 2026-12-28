namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>端末で選べるシェルです。先頭が通常ユーザーの既定です。</summary>
/// <param name="Name">表示用の実行ファイル名です。</param>
/// <param name="Path">接続先で確認した絶対パスです。</param>
public sealed record TerminalShell(string Name, string Path)
{
    /// <summary>この場所はユーザーごとに書き換えられるため、昇格して起動しません。</summary>
    /// <returns>Store 版 PowerShell のユーザー別起動口に該当するパスです。</returns>
    public static bool IsUserAlias(string? path) =>
        path is not null && path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(@"\pwsh.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>エイリアスと区別して案内する Store パッケージ内の実体を判定します。</summary>
    /// <returns>パッケージのバージョン別ディレクトリにある実行ファイルかを返します。</returns>
    public static bool IsStorePackage(string? path) =>
        path is not null && path.Contains(@"\WindowsApps\Microsoft.PowerShell_7.", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(@"\pwsh.exe", StringComparison.OrdinalIgnoreCase);
}
