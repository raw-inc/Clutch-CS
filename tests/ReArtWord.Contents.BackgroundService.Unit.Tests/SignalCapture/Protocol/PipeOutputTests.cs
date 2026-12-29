using ReArtWord.Contents.BackgroundService.SignalCapture.Capture;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.SignalCapture.Protocol.Tests;

/// <summary>OSのパイプ容量に依存せず、書き込みの待機上限を確認します。</summary>
public sealed class PipeOutputTests
{
    /// <summary>書き込みが完了しなくても、出力処理は期限で終了し、応答待ちを解除します。</summary>
    /// <returns>出力のタイムアウトと制御要求の取消の確認です。</returns>
    [Fact]
    public async Task StalledWriteReleasesPendingControlAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using BlockedOutput stream = new();
        PacketQueue queue = new();
        using WorkerSession session = new(new CaptureFactory(true), queue);
        PipeOutput output = new(stream, queue, session, TimeSpan.FromMilliseconds(100));
        Task send = output.SendAsync(new PipeEvent("hello"), timeout.Token);
        Task writing = output.RunAsync(timeout.Token);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => writing.WaitAsync(timeout.Token)).ConfigureAwait(true);
            Assert.False(timeout.IsCancellationRequested);
            Assert.True(stream.Pending);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(timeout.Token)).ConfigureAwait(true);
            Assert.False(timeout.IsCancellationRequested);
        }
        finally
        {
            stream.Release();
        }
    }

    /// <summary>OSの同期書き込みと同様、外部から解放するまで取消を受け付けません。</summary>
    private sealed class BlockedOutput : MemoryStream
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Pending
        {
            get; private set;
        }

        /// <summary>書き込みを開始し、明示的に解放するまで保留します。</summary>
        /// <returns>Release で完了するタスクです。</returns>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Pending = true;
            return new ValueTask(release.Task);
        }

        /// <summary>試験の終了時に保留した書き込みを完了します。</summary>
        internal void Release() => release.TrySetResult();
    }
}
