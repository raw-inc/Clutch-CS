using Xunit;
using Xunit.Sdk;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>通知を待っている間に元の処理が終了しても、終了理由を待機期限の超過と取り違えません。</summary>
public sealed class TestCheckpointTests
{
    /// <summary>片方しか到達しなかった場合も、残りの通知を待たず元の結果を報告します。</summary>
    /// <returns>開始通知を一つ残したまま確認できた結果です。</returns>
    [Fact]
    public async Task EarlyCompletionReportsTheResultWithoutTheMissingSignalAsync()
    {
        TaskCompletionSource missing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task both = Task.WhenAll(Task.CompletedTask, missing.Task);
        Task<Exception?> checking = Record.ExceptionAsync(() => TestCheckpoint.WaitAsync(both, operation.Task, reason => reason));
        Assert.False(checking.IsCompleted);
        operation.SetResult("Replication.RequiredAcknowledgementMissing");
        XunitException error = Assert.IsType<XunitException>(await checking.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true));
        Assert.Equal("Replication.RequiredAcknowledgementMissing", error.Message);
        Assert.False(missing.Task.IsCompleted);
    }

    /// <summary>元の処理が例外で終了した場合は、元の例外をそのまま返します。</summary>
    /// <returns>未到達の通知で隠されなかった例外です。</returns>
    [Fact]
    public async Task OriginalFailureIsPropagatedAsync()
    {
        InvalidDataException failure = new("prepare failed");
        TaskCompletionSource missing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task checking = TestCheckpoint.WaitAsync(missing.Task, Task.FromException(failure), "準備開始");
        Assert.True(checking.IsCompleted);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => checking).ConfigureAwait(true));
    }

    /// <summary>待機の期限に達しても、元の処理を再実行したり完了扱いにしたりしません。</summary>
    /// <returns>呼び出し元による待機の取り消しです。</returns>
    [Fact]
    public async Task CancellationLeavesOwnershipWithTheCallerAsync()
    {
        using CancellationTokenSource timeout = new();
        TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task checking = TestCheckpoint.WaitAsync(signal.Task, operation.Task, "準備開始", timeout.Token);
        await timeout.CancelAsync().ConfigureAwait(true);
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checking).ConfigureAwait(true);
        Assert.Equal(timeout.Token, error.CancellationToken);
        Assert.False(signal.Task.IsCompleted);
        Assert.False(operation.Task.IsCompleted);
    }
}
