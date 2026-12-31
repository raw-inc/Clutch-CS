using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>通信試験ではCoreが提供できる権限を選び、権限切替自体は専用試験で検証します。</summary>
internal static class TerminalTestRequest
{
    // Unix では sh とリンク先のシェルで動作が変わるため、実体のパスには置き換えません。
    internal static string CommandShell => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                                                                       : "/bin/sh";

    /// <summary>同名のシェルが複数あっても、試験で使う OS 標準のパスだけを選びます。</summary>
    /// <returns>接続先が提示した表記のままの絶対パスです。</returns>
    internal static string RequireShell(IEnumerable<TerminalShell> shells, string path)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase
                                                                  : StringComparison.Ordinal;
        TerminalShell? match = shells.SingleOrDefault(shell => string.Equals(shell.Path, path, comparison));
        Assert.True(match is not null, $"The test peer must advertise {path} in terminal.shells.");
        return match.Path;
    }

    /// <summary>通常ユーザーを優先し、CIなど通常トークンがない環境では管理者モードを明示します。</summary>
    /// <returns>新しいセッションの作成要求です。</returns>
    internal static async Task<TerminalRequest> CreateAsync(CorePeer core, string? shell = null, CancellationToken cancellationToken = default)
    {
        TerminalCapabilities available = await core.GetAsync<TerminalCapabilities>("terminal.capabilities", cancellationToken).ConfigureAwait(false);
        Assert.True(available.UserAvailable || available.AdministratorAvailable,
            $"Terminal unavailable: user={available.UserReason}; administrator={available.AdministratorReason}");
        return new(Guid.NewGuid(), Guid.NewGuid(), Elevated: !available.UserAvailable, Shell: shell);
    }
}
