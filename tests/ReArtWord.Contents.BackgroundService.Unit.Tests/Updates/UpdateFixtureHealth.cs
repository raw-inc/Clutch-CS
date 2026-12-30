using System.Diagnostics;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Infrastructure.Updates.Health;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Updates;

/// <summary>試験用 Peer の通知と稼働応答を、起動したプロセスの終了と並行して確認します。</summary>
internal static class UpdateFixtureHealth
{
    /// <summary>初回は子プロセスのハンドル、入れ替え後は通知で得た起動回と照合します。</summary>
    /// <returns>確認した起動回の稼働情報です。</returns>
    internal static async Task<JsonElement> ReadAsync(UpdatesOptions options, TimeSpan budget, Process? child, ProcessIdentity? expected, CancellationToken cancellationToken)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        UpdateObserver observer = new(UpdateObserver.Binding(options), options.ClusterId!);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = observer.ConfigureAwait(false);
        Task exit = ObserveExitAsync(child, deadline.CancelAsync, deadline.Token);
        Guid? instance = null;
        TimeSpan? first = null;
        string last = "未照会";
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                try
                {
                    PeerInfo peer = await observer.FindAsync("fixture-peer", cancellationToken: deadline.Token).ConfigureAwait(false);
                    instance = peer.InstanceId;
                    first ??= elapsed.Elapsed;
                    ManagementReply reply = await observer.SendAsync(peer.PeerId, peer.InstanceId, "health", null, true, deadline.Token).ConfigureAwait(false);
                    last = $"{reply.Outcome} {reply.Reason}";
                    if (reply.Outcome == EOutcome.Succeeded && reply.Value is not null)
                    {
                        JsonElement body = reply.Value.Json;
                        ProcessIdentity reported = ProcessIdentityReader.FromHealth(body);
                        string? peerId = body.GetProperty("peerId").GetString();
                        Guid reportedInstance = body.GetProperty("instanceId").GetGuid();
                        bool ready = body.GetProperty("ready").GetBoolean();
                        if (!string.Equals(peerId, peer.PeerId, StringComparison.Ordinal) || reportedInstance != instance
                            || expected is not null && reported != expected)
                        {
                            throw new InvalidDataException($"稼働応答が起動した実体と一致しません。expected={expected}, reported={reported}, instance={instance}");
                        }
                        if (ready && child?.HasExited != true && !deadline.IsCancellationRequested)
                        {
                            return body.Clone();
                        }
                        last = $"ready={ready}";
                    }
                    await Task.Delay(50, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 1 回の探索に与えられた時間と、起動全体の期限は異なります。再試行するのは照会だけです。
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            string announcement = first?.ToString() ?? "未受信";
            TimeSpan remaining = TimeSpan.FromTicks(Math.Max(0, (budget - elapsed.Elapsed).Ticks));
            string detail = $"expected={expected}, firstAnnouncement={announcement}, instance={instance}, health={last}, elapsed={elapsed.Elapsed}, remaining={remaining}";
            if (child?.HasExited == true)
            {
                throw new InvalidOperationException($"稼働確認前に試験用プロセスが終了しました。exitCode={child.ExitCode}, {detail}");
            }
            throw new TimeoutException($"試験用プロセスの稼働を確認できませんでした。{detail}");
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            await exit.ConfigureAwait(false);
        }
    }

    /// <summary>子が終了した時点で UDP 探索や応答待ちも打ち切ります。</summary>
    /// <returns>終了監視の完了です。</returns>
    private static async Task ObserveExitAsync(Process? child, Func<Task> cancel, CancellationToken cancellationToken)
    {
        if (child is null)
        {
            return;
        }
        try
        {
            await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await cancel().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 稼働確認が先に終わった場合は、終了監視だけを解除します。
        }
    }
}
