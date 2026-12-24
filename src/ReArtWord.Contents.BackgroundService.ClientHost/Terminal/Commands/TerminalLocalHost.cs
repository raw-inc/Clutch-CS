using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.ClientHost.Networking;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>明示したローカル URL から、この ClientHost と同じ OS ユーザーの専用パイプへ案内します。</summary>
internal sealed class TerminalLocalHost(TerminalEndpoint endpoint, TerminalBatches batches) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly Guid id = Guid.NewGuid();

    /// <summary>ブラウザーやプロキシ経由で CLI 用の接続を開始させません。</summary>
    /// <returns>接続名に使うこのプロセス固有の ID です。操作権は OS が確認します。</returns>
    internal IResult Discover(HttpContext context)
    {
        if (ClientHttpPolicy.ViewerAddress(context) is not { } address || !IPAddress.IsLoopback(address) || context.Request.Headers.Origin.Count != 0)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return Results.Ok(new { terminalEndpoint = id });
    }

    /// <summary>同じポートの Web サーバーを新たに起動せず、切断時にも常駐処理を維持します。</summary>
    /// <returns>受付停止と実行中の中継の回収です。</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        List<Task> clients = [];
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                clients.RemoveAll(task => task.IsCompleted);
                if (64 <= clients.Count)
                {
                    await Task.WhenAny(clients).WaitAsync(stoppingToken).ConfigureAwait(false);
                    continue;
                }
                TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                clients.Add(ServeAsync(ready, stoppingToken));
                await ready.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await Task.WhenAll(clients).ConfigureAwait(false);
            await batches.DrainAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>壊れた要求や接続解除の影響はこの一接続に限定します。</summary>
    /// <returns>パイプの回収までの処理です。</returns>
    private async Task ServeAsync(TaskCompletionSource ready, CancellationToken cancellationToken = default)
    {
        try
        {
            using NamedPipeServerStream pipe = new("clutch-terminal-" + id.ToString("N"), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            ready.TrySetResult();
            await endpoint.ServeAsync(pipe, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (TerminalPeers.Unconfirmed(error) || error is JsonException or ArgumentException or KeyNotFoundException)
        {
            if (!ready.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ready.TrySetResult();
        }
    }
}
