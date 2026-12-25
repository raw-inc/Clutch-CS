using System.Net.Sockets;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Terminal;

/// <summary>権限の違いで接続できない場合と、起動を要求した後の通信断を区別します。</summary>
public sealed class TerminalConnectionFailureTests
{
    /// <summary>Windows と Linux のどちらの拒否でも接続先や引数を例外本文から出力しません。</summary>
    [Fact]
    public void NamedPipeAccessDenialsHaveTheSameDiagnostic()
    {
        SocketException unix = new((int)SocketError.AccessDenied);
        UnauthorizedAccessException windows = new("private-pipe-name");
        (int Code, string Message)? denied = TerminalCli.ConnectionFailure(unix, false);
        Assert.NotNull(denied);
        Assert.Equal(6, denied.Value.Code);
        Assert.Contains("OS user", denied.Value.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-pipe-name", denied.Value.Message, StringComparison.Ordinal);
        Assert.Equal(denied, TerminalCli.ConnectionFailure(windows, false));
    }

    /// <summary>送信後に接続を失った場合は未実行とみなさず、元の要求の確認を促します。</summary>
    [Theory]
    [InlineData(SocketError.AccessDenied)]
    [InlineData(SocketError.ConnectionReset)]
    public void DisconnectAfterDispatchRemainsUnconfirmed(SocketError code)
    {
        (int Code, string Message)? failure = TerminalCli.ConnectionFailure(new SocketException((int)code), true);
        Assert.NotNull(failure);
        Assert.Equal(5, failure.Value.Code);
        Assert.Contains("unconfirmed", failure.Value.Message, StringComparison.Ordinal);
    }

    /// <summary>通信と無関係な不具合まで接続不能として処理しません。</summary>
    [Fact]
    public void UnexpectedErrorsRemainVisible()
        => Assert.Null(TerminalCli.ConnectionFailure(new ArithmeticException(), false));
}
