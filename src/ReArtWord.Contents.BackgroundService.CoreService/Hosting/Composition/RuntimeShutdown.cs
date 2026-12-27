using Microsoft.Extensions.Hosting;

namespace ReArtWord.Contents.BackgroundService.CoreService.Hosting.Composition;

/// <summary>常駐処理の停止後、ホストが停止完了を通知する前に、保存とクラスター通信の終了を待ちます。</summary>
internal sealed class RuntimeShutdown(Func<Task> drain) : IHostedService
{
    // 起動に失敗すると Host.StopAsync を経ずに DI が所有物を破棄します。
    // 通常停止と破棄のどちらから呼ばれても、同じ終了処理を一度だけ実行します。
    private readonly Lazy<Task> completion = new(drain);
    private volatile bool stopping;

    /// <summary>停止開始後は、新しい処理の受付を止めます。</summary>
    internal bool Stopping => stopping;

    /// <summary>起動処理は RuntimeWorker が行います。</summary>
    /// <returns>起動の完了です。</returns>
    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>停止期限を過ぎた場合も、保存中のデータを残したまま通信や保存先を解放しません。</summary>
    /// <returns>開始済みの終了処理と通信の停止です。</returns>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        stopping = true;
        return completion.Value;
    }

    /// <summary>互換保存には他の Peer との通信が必要なため、保存を試みた後に生存通知と管理受付を止めます。</summary>
    /// <returns>同じ Peer が再起動しても、旧実体から通知を送らない状態です。</returns>
    internal static async Task DrainAsync(ServiceRuntime runtime, CancellationToken cancellationToken = default)
    {
        runtime.ManagementStarted = false;
        try
        {
            using (runtime.ScheduledInputs)
            {
                await runtime.Scripts.DisposeAsync().ConfigureAwait(false);
                foreach (Guid id in runtime.Executor.Running)
                {
                    await runtime.Executor.RequestCancellationAsync(id, cancellationToken).ConfigureAwait(false);
                }
                await ((IAsyncDisposable)runtime.Sources).DisposeAsync().ConfigureAwait(false);
                await runtime.Concurrency.DisposeAsync().ConfigureAwait(false);
                await runtime.ExecutionJournal.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            await runtime.FileTransactions.PrepareStopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await runtime.Cluster.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
