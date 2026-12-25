using System.Buffers.Binary;
using System.Security.Principal;
using System.Text;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.CoreService.Terminal;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Management;

/// <summary>Core と実行ユーザーのシェルが異なる場合の候補と権限の境界を確認します。</summary>
public sealed class TerminalStorePowerShellTests
{
    private static string Alias => @"C:\Users\stage\AppData\Local\Microsoft\WindowsApps\pwsh.exe";
    private static string Package => @"C:\Program Files\WindowsApps\Microsoft.PowerShell_7.6.0.0_x64__8wekyb3d8bbwe\pwsh.exe";

    /// <summary>通常版と Store 版の併存時は、既定と明示した起動先を変えません。</summary>
    [Fact]
    public void UserAliasDoesNotReplaceTheDefaultOrAnExplicitPackagePath()
    {
        string standard = @"C:\Program Files\PowerShell\7\pwsh.exe";
        TerminalShellCatalog catalog = new([standard, Package]);
        Assert.Equal([standard, Alias, Package], catalog.ForUser(Alias).Select(item => item.Path));
        Assert.Equal(standard, catalog.Resolve(null, Alias));
        Assert.Equal(Package, catalog.Resolve(Package, Alias));
        Assert.Equal(Alias, catalog.Resolve(Alias, Alias));
        Assert.Equal([standard, Package], catalog.Shells.Select(item => item.Path));
    }

    /// <summary>ログオン中の利用者や登録が変わったとき、前の利用者のパスを固定候補へ戻しません。</summary>
    [Fact]
    public void ReplacingOrDisablingAnAliasInvalidatesTheOldSelection()
    {
        string alternate = @"D:\Users\operator\AppData\Local\Microsoft\WindowsApps\pwsh.exe";
        string ordinary = @"C:\Windows\System32\cmd.exe";
        TerminalShellCatalog catalog = new([Alias, ordinary, Alias]);
        Assert.Equal([Alias, ordinary], catalog.ForUser(Alias).Select(item => item.Path));
        Assert.Equal(Alias, catalog.Resolve(null, Alias));
        Assert.Equal([ordinary, alternate], catalog.ForUser(alternate).Select(item => item.Path));
        Assert.Equal(ordinary, catalog.Resolve(null));
        Assert.Throws<ArgumentException>(() => catalog.Resolve(Alias, alternate));
        Assert.Throws<ArgumentException>(() => catalog.Resolve(Alias));
        Assert.Throws<ArgumentException>(() => catalog.Resolve(ordinary + ".other", Alias));
    }

    /// <summary>サービスの PATH に起動口が含まれても、管理者や SYSTEM の起動には使いません。</summary>
    [Theory]
    [InlineData("admin")]
    [InlineData("system")]
    public void ElevatedSessionsNeverInheritTheInteractiveAlias(string privilege)
    {
        string machine = @"C:\Windows\System32\cmd.exe";
        TerminalShellCatalog catalog = new([Alias, machine]);
        TerminalRequest request = new(Guid.NewGuid(), Guid.NewGuid(), Elevated: true);
        TerminalPrincipal principal = new("test", "test", privilege, false);
        Assert.Equal(machine, catalog.SelectShell(request, principal));
        Assert.Throws<ArgumentException>(() => catalog.SelectShell(request with { Shell = Alias }, principal));
    }

    /// <summary>PATH にパッケージ別のリンクがあっても、無効にした個人用の登録を復活させません。</summary>
    [Fact]
    public void PackageSpecificUserLinkIsNotAnIndependentShell()
    {
        string appLink = @"C:\Users\stage\AppData\Local\Microsoft\WindowsApps\Microsoft.PowerShell_8wekyb3d8bbwe\pwsh.exe";
        TerminalShellCatalog catalog = new([appLink, Package]);
        Assert.Equal(Package, Assert.Single(catalog.ForUser(null)).Path);
        Assert.Throws<ArgumentException>(() => catalog.Resolve(appLink, Alias));
        Assert.Throws<ArgumentException>(() => catalog.Resolve(appLink));
    }

    /// <summary>権限確認と起動の間にユーザーが切り替わった場合、別の SID の登録は選びません。</summary>
    [WindowsFact]
    public void AnotherUsersTokenCannotConfirmTheSelectedAlias()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        Assert.Null(WindowsPowerShellAlias.Read(current, "S-1-0-0"));
    }

    /// <summary>起動口を追加しても候補数の上限と既定を維持します。</summary>
    [Fact]
    public void BoundedCatalogIncludesTheUserAliasOnce()
    {
        string[] paths = Enumerable.Range(1, 64).Select(n => FormattableString.Invariant($"/bin/shell-{n}")).ToArray();
        TerminalShellCatalog catalog = new(paths);
        IReadOnlyList<TerminalShell> items = catalog.ForUser(Alias);
        Assert.Equal(64, items.Count);
        Assert.Equal(paths[0], items[0].Path);
        Assert.Single(items, item => TerminalShell.IsUserAlias(item.Path));
    }

    /// <summary>パッケージ更新後も同じ登録を識別し、他のアプリや不完全な登録を除外します。</summary>
    [WindowsFact]
    public void OnlyAnIntactPowerShellAppLinkMatches()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        byte[] original = Link(Package);
        Assert.True(WindowsPowerShellAlias.IsPowerShellLink(original));
        Assert.True(WindowsPowerShellAlias.IsPowerShellLink(Link(Package.Replace("7.6.0.0", "7.7.1.0", StringComparison.Ordinal))));
        Assert.False(WindowsPowerShellAlias.IsPowerShellLink(original.AsSpan(0, original.Length - 2)));
        Assert.False(WindowsPowerShellAlias.IsPowerShellLink(Link(Package, "Other_8wekyb3d8bbwe")));
        Assert.False(WindowsPowerShellAlias.IsPowerShellLink(Link(@"C:\Temp\pwsh.exe")));
        Assert.False(WindowsPowerShellAlias.IsPowerShellLink(Link(Package.Replace("pwsh.exe", "another.exe", StringComparison.Ordinal))));
        original[0] = 0;
        Assert.False(WindowsPowerShellAlias.IsPowerShellLink(original));
    }

    /// <summary>Windows が返す APPEXECLINK の検査に必要な部分だけを組み立てます。</summary>
    /// <returns>別のパッケージや更新前後の登録を模擬したバイト列です。</returns>
    private static byte[] Link(string target, string family = "Microsoft.PowerShell_8wekyb3d8bbwe")
    {
        byte[] fields = Encoding.Unicode.GetBytes($"{family}\0{family}!App\0{target}\0");
        byte[] buffer = new byte[12 + fields.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0x8000001b);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), checked((ushort)(buffer.Length - 8)));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8), 3);
        fields.CopyTo(buffer, 12);
        return buffer;
    }
}
