namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>直接起動への対応と権限ごとの実行ユーザーを示します。</summary>
/// <param name="User">通常権限。</param>
/// <param name="Administrator">管理者権限または明示指定が必要な SYSTEM。</param>
/// <param name="Pty">疑似端末を利用できるか。</param>
/// <param name="Direct">直接起動を利用できるか。</param>
/// <param name="UserReason">通常権限を使えない理由。</param>
/// <param name="AdministratorReason">管理者権限を使えない理由。</param>
public sealed record TerminalAccess(TerminalPrincipal? User, TerminalPrincipal? Administrator, bool Pty, bool Direct, string? UserReason,
    string? AdministratorReason)
{
    /// <summary>別の権限やアカウントへの代替起動はしません。</summary>
    /// <returns>指定した権限で利用できるアカウントです。</returns>
    public TerminalPrincipal? Select(string privilege) => privilege switch
    {
        "user" => User,
        "admin" or "system" when string.Equals(Administrator?.Privilege, privilege, StringComparison.Ordinal) => Administrator,
        _ => null,
    };
}
