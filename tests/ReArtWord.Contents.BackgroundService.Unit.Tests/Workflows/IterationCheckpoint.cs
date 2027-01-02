using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;

/// <summary>反復中の通知を、実行そのものの終了と区別して待ちます。</summary>
internal static class IterationCheckpoint
{
    // 最初の要素の開始が遅れても、次の要素の開始を待つ時間が短くならないように、段階ごとに上限を設けます。
    internal static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    /// <summary>先に反復が終了した場合は、届かなかった通知と実際の終了理由を報告します。</summary>
    /// <returns>指定した段階に到達するまでの待機です。</returns>
    internal static async Task WaitAsync(Task signal, Task<ExecutionReport> execution, string stage, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource guard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!cancellationToken.CanBeCanceled)
        {
            guard.CancelAfter(Guard);
        }
        try
        {
            await TestCheckpoint.WaitAsync(signal, execution, report => $"{stage}の前に反復が終了しました。{Describe(report)}",
                guard.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (guard.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !execution.IsCanceled)
        {
            Assert.Fail($"{stage}を確認できませんでした。実行状態: {execution.Status}");
        }
    }

    /// <summary>結果が確定した後で、未実行や失敗になったノードの理由も確認できるようにします。</summary>
    /// <returns>実行結果とノードごとの理由コードです。</returns>
    internal static string Describe(ExecutionReport report)
    {
        IEnumerable<string> reasons = report.Nodes.SelectMany(node => node.Targets
            .Where(target => target.Result.Outcome != EOutcome.Succeeded)
            .Select(target => $"{node.NodeId}: {target.Result.ReasonCode}"));
        return $"結果: {report.Outcome} {string.Join(", ", reasons)}".TrimEnd();
    }
}
