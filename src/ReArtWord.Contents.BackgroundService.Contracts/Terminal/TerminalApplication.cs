namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>アプリを直接起動するための指定です。シェルのコマンド文字列には変換しません。</summary>
/// <param name="Executable">接続先の実行ファイル名またはパス。</param>
/// <param name="Arguments">空文字も含む引数の配列。</param>
/// <param name="Cwd">接続先の作業ディレクトリ。</param>
/// <param name="Input">標準入力を転送するか。</param>
/// <param name="Pty">共有端末で起動するか。</param>
/// <param name="TimeoutSeconds">各プロセスの実行上限（秒）。</param>
public sealed record TerminalApplication(string Executable, IReadOnlyList<string> Arguments, string? Cwd, bool Input, bool Pty, int? TimeoutSeconds)
{
    /// <summary>実行前に引数の範囲と欠落を確認します。</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Executable);
        ArgumentNullException.ThrowIfNull(Arguments);
        if (Cwd is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(Cwd);
        }
        if (Arguments.Any(value => value is null || value.Contains('\0', StringComparison.Ordinal))
            || Executable.Contains('\0', StringComparison.Ordinal) || Cwd?.Contains('\0', StringComparison.Ordinal) == true
            || TimeoutSeconds is < 1 || 86400 < TimeoutSeconds)
        {
            throw new ArgumentException("Invalid terminal application arguments.");
        }
    }
}
