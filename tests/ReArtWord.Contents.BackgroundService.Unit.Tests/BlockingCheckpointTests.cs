using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests;

/// <summary>同期処理の検証に失敗した場合も、ワーカーを解放して元の失敗を報告します。</summary>
public sealed class BlockingCheckpointTests
{
    /// <summary>確認中に例外が発生しても、停止中の処理を残しません。</summary>
    /// <returns>待機した処理の完了と、観測側の例外の確認です。</returns>
    [Fact]
    public async Task ObservationFailureReleasesTheBlockedWorkerAsync()
    {
        using BlockingCheckpoint checkpoint = new();
        Task<int> worker = BlockingCheckpoint.RunDedicated(() =>
        {
            checkpoint.Hold();
            return 42;
        });

        InvalidOperationException failure = new("Observation failed.");
        Exception? error = await Record.ExceptionAsync(() => checkpoint.ObserveAsync<bool>(worker, (started, finished) =>
        {
            Assert.True(started);
            Assert.False(finished.WaitOne(TimeSpan.Zero));
            throw failure;
        })).ConfigureAwait(true);

        Assert.Equal(42, await worker.WaitAsync(BlockingCheckpoint.Guard).ConfigureAwait(true));
        Assert.Same(failure, error);
    }
}
