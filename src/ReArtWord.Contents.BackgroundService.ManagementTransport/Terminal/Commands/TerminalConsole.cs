using System.Text.Json;
using System.Threading.Channels;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>共有端末の履歴と現在の出力を順に表示し、入力に連番を付けます。</summary>
internal sealed class TerminalConsole(Stream pipe) : IDisposable
{
    private readonly SemaphoreSlim sending = new(1);
    private readonly Channel<TerminalView> approvals = Channel.CreateBounded<TerminalView>(1);

    /// <summary>端末設定を必ず復元します。接続の解除はアプリの終了とは区別します。</summary>
    /// <returns>プロセス終了、操作権の交代、または接続解除の結果です。</returns>
    internal static async Task<int> InteractAsync(Stream stream, TerminalCommand command, JsonElement connection, CancellationToken cancellationToken = default)
    {
        JsonElement peer = connection.GetProperty("target");
        string banner = $"{peer.GetProperty("clusterId")}/{peer.GetProperty("peerId")} ({peer.GetProperty("hostId")})"
            + $" {connection.GetProperty("application")} sessionId={connection.GetProperty("sessionId")}";
        await Console.Error.WriteLineAsync(JsonSerializer.Serialize(banner), cancellationToken).ConfigureAwait(false);
        using TerminalConsole console = new(stream);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool interactive = command.Application?.Input ?? true;
        using TerminalConsoleMode mode = new(interactive);
        using Task<int> output = console.OutputAsync(stop.Token);
        using Task input = console.InputAsync(interactive, stop.Token);
        try
        {
            if (await Task.WhenAny(output, input).ConfigureAwait(false) == input)
            {
                await input.ConfigureAwait(false);
                return 130;
            }
            return await output.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(input, output).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>出力を読み切り、描画した位置だけを確認応答します。</summary>
    /// <returns>アプリの終了コードに応じた CLI の終了コードです。</returns>
    private async Task<int> OutputAsync(CancellationToken cancellationToken = default)
    {
        using Stream stdout = Console.OpenStandardOutput();
        long offset = 0;
        bool lost = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            JsonElement frame = await TerminalPackets.ReadAsync<JsonElement>(pipe, TerminalWire.MaximumMessageBytes, cancellationToken).ConfigureAwait(false);
            switch (frame.GetProperty("type").GetString())
            {
                case "output":
                    TerminalOutput result = frame.GetProperty("output").Deserialize<TerminalOutput>(ContractJson.Options)!;
                    if (result.Offset != offset)
                    {
                        lost = true;
                        await Console.Error.WriteLineAsync($"Terminal output missing: {result.Offset - offset} bytes.", cancellationToken).ConfigureAwait(false);
                    }
                    byte[] bytes = Convert.FromBase64String(result.Data);
                    await stdout.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
                    offset = result.NextOffset;
                    await SendAsync(new("consumed", Offset: offset), cancellationToken).ConfigureAwait(false);
                    break;
                case "ready":
                    if (!Console.IsInputRedirected)
                    {
                        // 履歴中のカーソル位置問い合わせなどに手元の端末が返した応答は送信しません。
                        while (Console.KeyAvailable)
                        {
                            _ = Console.ReadKey(true);
                        }
                    }
                    goto case "ack";
                case "ack":
                    await approvals.Writer.WriteAsync(frame.GetProperty("session").Deserialize<TerminalView>(ContractJson.Options)!, cancellationToken).ConfigureAwait(false);
                    break;
                case "closed":
                    return await FinishAsync(frame, lost, cancellationToken).ConfigureAwait(false);
                default: throw new InvalidDataException("Unknown terminal frame.");
            }
        }
        return 130;
    }

    /// <summary>所有者交代ではアプリ自体の終了を報告しません。</summary>
    /// <returns>成功、失敗または未確認です。</returns>
    private static async Task<int> FinishAsync(JsonElement frame, bool lost, CancellationToken cancellationToken = default)
    {
        string key = "processExitCode";
        if (!frame.TryGetProperty(key, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
        {
            await Console.Error.WriteLineAsync($"Terminal disconnected: {frame.GetProperty("reason")}", cancellationToken).ConfigureAwait(false);
            return 5;
        }
        int exit = value.GetInt32();
        await Console.Error.WriteLineAsync($"processExitCode={exit}", cancellationToken).ConfigureAwait(false);
        string timedOut = "timedOut";
        bool expired = frame.TryGetProperty(timedOut, out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
        return exit == 0 && !lost && !expired ? 0
                                              : 4;
    }

    /// <summary>入力は前の受理を確認してから一度だけ送ります。EOF だけで共有端末を閉じません。</summary>
    /// <returns>手元の接続解除または中断です。</returns>
    private async Task InputAsync(bool interactive, CancellationToken cancellationToken = default)
    {
        TerminalView state = await approvals.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        int columns = 100, rows = 30;
        while (!cancellationToken.IsCancellationRequested)
        {
            byte[] data = [];
            int width = columns, height = rows;
            if (!Console.IsOutputRedirected)
            {
                width = Math.Clamp(Console.WindowWidth, 20, 400);
                height = Math.Clamp(Console.WindowHeight, 5, 200);
            }
            if (interactive && Console.IsInputRedirected)
            {
                data = await ReadRedirectedAsync(cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (interactive && Console.KeyAvailable)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                if (key.KeyChar == 29)
                {
                    return;
                }
                data = TerminalConsoleMode.Encode(key);
            }
            if (data.Length == 0 && columns == width && rows == height)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                continue;
            }
            columns = width;
            rows = height;
            TerminalRequest input = new(state.SessionId, state.Owner, state.Sequence, Data: Convert.ToBase64String(data), Columns: width, Rows: height);
            await SendAsync(new("input", input), cancellationToken).ConfigureAwait(false);
            state = await approvals.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Windows ではリダイレクトされたコンソールの同期読み取りをキャンセルできないため、受信処理から切り離します。</summary>
    /// <returns>読み取った入力です。手元の標準入力はこの CLI プロセスだけが使います。</returns>
    private static Task<byte[]> ReadRedirectedAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            using Stream input = Console.OpenStandardInput();
            byte[] data = new byte[4096];
            int count = input.Read(data);
            return data[..count];
        }, cancellationToken).WaitAsync(cancellationToken);

    /// <summary>描画確認とキー入力のフレームが交じらないようにします。</summary>
    /// <returns>一件の送信完了です。</returns>
    private async Task SendAsync(TerminalStreamInput value, CancellationToken cancellationToken = default)
    {
        await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TerminalPackets.WriteAsync(pipe, value, 16380, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sending.Release();
        }
    }

    /// <summary>入出力の終了後に排他制御を解放します。</summary>
    public void Dispose() => sending.Dispose();
}
