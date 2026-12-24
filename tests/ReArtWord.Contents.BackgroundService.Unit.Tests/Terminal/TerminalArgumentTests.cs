using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Terminal;

/// <summary>既存の管理コマンドとアプリの引数を、端末の対象指定に取り込みません。</summary>
public sealed class TerminalArgumentTests
{
    private static readonly string[] prefix = ["--url", "http://127.0.0.1:5081/"];

    /// <summary>オプション値とコマンド位置を区別します。</summary>
    [Theory]
    [InlineData("--cluster studio --peer terminal status", false)]
    [InlineData("--cluster terminal --peer a workflow list", false)]
    [InlineData("secret set --name terminal --stdin", false)]
    [InlineData("service run --config terminal", false)]
    [InlineData("--cluster studio --peer terminal terminal open", true)]
    [InlineData("--all-peers --cluster a terminal targets", true)]
    public void RecognizesOnlyTheCommandPosition(string text, bool expected)
    {
        ArgumentNullException.ThrowIfNull(text);
        Assert.Equal(expected, TerminalInvocation.IsTerminal([.. prefix, .. text.Split(' ')]));
    }

    /// <summary>対象の省略・混在と、計画の差し替えを送信前に拒否します。</summary>
    [Theory]
    [InlineData("--cluster a terminal targets")]
    [InlineData("--peer a/x --peer y terminal list")]
    [InlineData("--peer a/x --peer b/y terminal list")]
    [InlineData("--peer a/x/y terminal list")]
    [InlineData("--peer a/ terminal list")]
    [InlineData("--peer /x terminal list")]
    [InlineData("--peer a/b --peer a/b terminal list")]
    [InlineData("--peer a/b --exclude-peer c terminal targets")]
    [InlineData("--cluster a --all-peers --exclude-peer c --exclude-peer c terminal list")]
    [InlineData("--cluster a --all-peers --peer b terminal preview -- tool")]
    [InlineData("--cluster a --all-peers terminal exec -- tool")]
    [InlineData("--cluster a --all-peers terminal open")]
    [InlineData("--peer a/x --peer a/y terminal shells")]
    [InlineData("--peer a/x --peer a/y terminal exec -i -- tool")]
    [InlineData("--peer a/x terminal exec --shell pwsh -- tool")]
    [InlineData("--peer a/x terminal exec -it -d -- tool")]
    [InlineData("--peer a/x terminal exec -it --json -- tool")]
    [InlineData("--peer a/x terminal exec --timeout 0 -- tool")]
    [InlineData("--peer a/x terminal exec --admin --system -- tool")]
    [InlineData("--peer a/x terminal exec --privilege user --admin -- tool")]
    [InlineData("--peer a/x terminal exec --privilege unknown -- tool")]
    [InlineData("--peer a/x terminal exec -d -i -- tool")]
    [InlineData("--peer a/x terminal open --admin --admin")]
    [InlineData("--peer a/x terminal exec tool")]
    [InlineData("--peer a/x terminal exec --")]
    [InlineData("--peer a/x terminal attach")]
    [InlineData("--peer a/x terminal open --json")]
    [InlineData("--peer a/x terminal preview -i -- tool")]
    [InlineData("--peer a/x terminal preview --parallel 0 -- tool")]
    [InlineData("--peer a/x terminal preview --parallel 17 -- tool")]
    [InlineData("--cluster a terminal start")]
    [InlineData("--cluster a terminal status")]
    [InlineData("--cluster a terminal start --plan-id 11111111111111111111111111111111 -- tool")]
    [InlineData("--cluster a --peer b terminal start --plan-id 11111111111111111111111111111111")]
    [InlineData("--cluster a terminal status --operation-id 11111111111111111111111111111111 --all-peers")]
    [InlineData("--cluster a terminal start --plan-id 11111111111111111111111111111111 --parallel 2")]
    public void RejectsInvalidCombinations(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Assert.ThrowsAny<ArgumentException>(() => TerminalInvocation.Parse([.. prefix, .. text.Split(' ')]));
    }

    /// <summary>試験機の権限によらず、SYSTEM と管理者を相互に代用しないことを確認します。</summary>
    [Theory]
    [InlineData(null, "user", "user")]
    [InlineData("--admin", "admin", "admin")]
    [InlineData("--system", "system", "system")]
    [InlineData(null, "admin", null)]
    [InlineData(null, "system", null)]
    [InlineData("--admin", "system", null)]
    [InlineData("--system", "admin", null)]
    [InlineData("--admin", "user", null)]
    [InlineData("--system", "user", null)]
    public void UsesOnlyTheRequestedPrivilege(string? option, string available, string? expected)
    {
        string[] options = option is null ? []
                                          : [option];
        TerminalCommand command = TerminalInvocation.Parse([.. prefix, "--peer", "studio/render", "terminal", "open", .. options]).Command;
        TerminalPrincipal account = new("test", "id", available, false);
        bool regular = available is "user";
        TerminalAccess access = regular ? new(account, null, true, true, null, "unavailable")
                                        : new(null, account, true, true, "unavailable", null);
        Assert.Equal(expected, access.Select(command.Privilege)?.Privilege);
    }

    /// <summary>クラスターを明示した場合はピア名を分割・正規化しません。</summary>
    [Fact]
    public void ExactTargetNamesAndApplicationArguments()
    {
        string[] args = ["", "日本 語", "--stdin", "secret", "--peer", "--version", "--", "/a", "a\"b"];
        TerminalCommand command = TerminalInvocation.Parse([.. prefix, "--cluster", "studio", "--peer", "rack/01", "terminal", "exec", "-it", "--", "tool", .. args]).Command;
        Assert.Equal("rack/01", Assert.Single(command.Peers));
        Assert.True(command.Application!.Input && command.Application.Pty);
        Assert.Equal(args, command.Application.Arguments);
        TerminalCommand multiple = TerminalInvocation.Parse([.. prefix, "--peer", "c/x", "--peer", "c/X", "--peer", "c/a,b", "--peer", "c/%2F*", "terminal", "list"]).Command;
        Assert.Equal(["x", "X", "a,b", "%2F*"], multiple.Peers);
    }

    /// <summary>接続先のポートを勝手に変えず、ローカル以外の URL を許可しません。</summary>
    [Theory]
    [InlineData("http://192.0.2.1:5081/")]
    [InlineData("http://user:pass@localhost/")]
    [InlineData("http://127.0.0.1:5500/other")]
    [InlineData("http://localhost/?redirect=true")]
    [InlineData("file:///var/tmp/file")]
    public void RejectsOtherOrigins(string text)
        => Assert.ThrowsAny<ArgumentException>(() => TerminalInvocation.Parse(["--url", text, "--peer", "studio/a", "terminal", "targets"]));
}
