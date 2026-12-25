namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>選択した権限で実際に起動できるアカウントです。</summary>
/// <param name="User">接続先のアカウント名。</param>
/// <param name="Identity">ユーザーの識別子。</param>
/// <param name="Privilege">user、admin または system。</param>
/// <param name="Strict">Windows の通常権限を厳格に判定する設定。</param>
public sealed record TerminalPrincipal(string User, string Identity, string Privilege, bool Strict);
