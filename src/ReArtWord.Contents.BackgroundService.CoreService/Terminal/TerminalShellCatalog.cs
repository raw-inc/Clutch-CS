using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>Core 起動時のシェル一覧と、今回の通常ユーザーだけが使える起動口を区別します。</summary>
internal sealed class TerminalShellCatalog
{
    private readonly Dictionary<string, int> aliasSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly int extraSlot;

    /// <summary>サービスの PATH に含まれる個人用エイリアスは、固定候補として信頼しません。</summary>
    internal TerminalShellCatalog(IReadOnlyList<string> paths)
    {
        List<TerminalShell> entries = [];
        foreach (string path in paths)
        {
            if (TerminalShell.IsUserAlias(path))
            {
                aliasSlots.TryAdd(path, entries.Count);
                continue;
            }
            entries.Add(new(Path.GetFileNameWithoutExtension(path), path));
        }
        Shells = entries.AsReadOnly();

        // PATH にないエイリアスを追加しても、既定のシェルは変更しません。
        int package = entries.FindIndex(item => TerminalShell.IsStorePackage(item.Path));
        extraSlot = 0 < package ? package
                                : entries.Count;
    }

    /// <summary>管理者・SYSTEM にも提示できる起動時の候補です。</summary>
    internal IReadOnlyList<TerminalShell> Shells
    {
        get;
    }

    /// <summary>現在の利用者に登録された起動口を、上限内で一度だけ追加します。</summary>
    /// <returns>セッション間で利用者の情報を共有しない、今回の候補一覧です。</returns>
    internal IReadOnlyList<TerminalShell> ForUser(string? alias)
    {
        if (alias is null || !TerminalShell.IsUserAlias(alias))
        {
            return Shells;
        }
        List<TerminalShell> items = Shells.Take(63).ToList();
        int slot = aliasSlots.GetValueOrDefault(alias, extraSlot);
        items.Insert(Math.Min(slot, items.Count), new("pwsh", alias));
        return items;
    }

    /// <summary>通常ユーザーの起動に限り、選択されたエイリアスを実行アカウントで再確認します。</summary>
    /// <returns>今回起動するシェルの絶対パスです。</returns>
    internal string SelectShell(TerminalRequest request, TerminalPrincipal principal)
    {
        string? alias = null;
        string user = "user";
        if (OperatingSystem.IsWindows() && !request.Elevated && string.Equals(principal.Privilege, user, StringComparison.Ordinal)
            && (request.Shell is null || TerminalShell.IsUserAlias(request.Shell)))
        {
            alias = WindowsPowerShellAlias.Find(principal.Strict, principal.Identity);
        }
        return Resolve(request.Shell, alias);
    }

    /// <summary>明示した候補がなくなった場合は、同名の別ファイルや既定シェルに置き換えません。</summary>
    /// <returns>確認した絶対パスです。</returns>
    internal string Resolve(string? requested, string? alias = null)
    {
        IReadOnlyList<TerminalShell> items = ForUser(alias);
        if (requested is null)
        {
            if (items.Count == 0)
            {
                throw new InvalidOperationException("No executable shell was found at Core startup.");
            }
            return items[0].Path;
        }
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase
                                                                  : StringComparison.Ordinal;
        TerminalShell? selected = items.FirstOrDefault(shell => string.Equals(shell.Path, requested, comparison));
        if (selected is null && TerminalShell.IsUserAlias(requested))
        {
            throw new ArgumentException("Select a user session and check the PowerShell app execution alias on this PC. Refresh the shell list.", nameof(requested));
        }
        return selected?.Path ?? throw new ArgumentException("Select a shell from this Core's catalog.", nameof(requested));
    }
}
