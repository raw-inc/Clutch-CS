using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using Xunit;
using Xunit.Sdk;
using static ReArtWord.Contents.BackgroundService.Integration.Tests.ScheduleHandoffTests;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実行履歴の到着順にかかわらず、再確認と実際の追記を区別します。</summary>
public sealed class ScheduledExecutionHistoryTests
{
    /// <summary>先に届いた結果と完了済みの確認だけでは、まだファイルを読みません。</summary>
    [Theory]
    [InlineData("success", "completed")]
    [InlineData("completed", "success")]
    public void RecheckDoesNotReplaceEitherAppend(string first, string last)
    {
        ExecutionReport check = Report("alreadyCompleted");
        Assert.False(BothAppendsConfirmed([check]));
        Assert.False(BothAppendsConfirmed([Report(first), check]));
        Assert.True(BothAppendsConfirmed([Report(first), check, Report(last)]));
        Assert.True(BothAppendsConfirmed([check, Report(last), Report(first)]));
        Assert.True(BothAppendsConfirmed([Report(first), Report(last), check]));
    }

    /// <summary>二重の発火・終了、想定外の通知や、再確認中の追記を見逃しません。</summary>
    [Theory]
    [InlineData("success", false, false)]
    [InlineData("completed", false, false)]
    [InlineData("unexpected", false, false)]
    [InlineData("alreadyCompleted", true, false)]
    [InlineData("alreadyCompleted", false, true)]
    public void UnexpectedEffectsAreRejected(string route, bool tick, bool complete)
    {
        ExecutionReport extra = Report(route, tick, complete);
        _ = Assert.ThrowsAny<XunitException>(() => BothAppendsConfirmed([Report("success"), Report("completed"), extra]));
    }

    /// <summary>失敗した実行は、追記を伴わない確認であっても無視しません。</summary>
    [Fact]
    public void FailedReportIsNotIgnored()
    {
        ExecutionReport failed = Report("alreadyCompleted") with { Outcome = EOutcome.Failed };
        _ = Assert.ThrowsAny<XunitException>(() => BothAppendsConfirmed([failed, Report("success"), Report("completed")]));
    }

    /// <summary>発火、正常終了、完了済みの確認に対して各ノードの結果を組み立てます。</summary>
    /// <returns>下流の未実行も含めた一回分の履歴です。</returns>
    private static ExecutionReport Report(string route, bool extraTick = false, bool extraComplete = false)
    {
        static NodeExecutionReport Node(string id, NodeResult result) => new(id, result.Outcome, [new("a", result)]);
        static NodeResult Append(bool selected) => selected ? NodeResult.Success()
                                                            : NodeResult.Failure("input.missing", "対象外の経路です。", EOutcome.NotExecuted);
        return new(Guid.NewGuid(), "scheduled-once", "rev", EOutcome.Succeeded, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        [
            Node("timer", NodeResult.Success(route: route)),
            Node("tick", Append(extraTick || route is "success")),
            Node("complete", Append(extraComplete || route is "completed")),
        ]);
    }
}
