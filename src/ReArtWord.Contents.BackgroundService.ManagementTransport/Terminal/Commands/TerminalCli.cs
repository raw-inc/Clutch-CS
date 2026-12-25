using System.IO.Pipes;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>既に稼働しているローカル ClientHost に接続する Terminal の共通入口です。</summary>
public static class TerminalCli
{
    private static readonly JsonSerializerOptions display = new() { WriteIndented = true };
    private static string Help => """
        Connect to a running local ClientHost. Choose one of these forms:
          ReArtWord.Contents.BackgroundService.CommandLine --url URL --cluster NAME --peer ID terminal ACTION [OPTIONS]
          Clutch-CS.ClientHost terminal ACTION --url URL --cluster NAME --peer ID [OPTIONS]
        On Windows, add .exe. URL is the configured loopback address, e.g. http://127.0.0.1:5081/.
        ClientHost requires terminal as its first argument. Without it, --listen and --state configure the server.

        Actions:
          terminal targets | list                          --peer ID ... or --all-peers [--exclude-peer ID ...]
          terminal shells | capabilities                   one peer; show paths or available users and privileges
          terminal open [--shell PATH]                     shared shell
          terminal exec [-i] [-t] [-d] [--cwd DIR] [--timeout SEC] [--operation-id GUID] -- APP [ARG ...]
          terminal preview [--expect-count N] [--parallel 1..16] [--timeout SEC] [--cwd DIR] -- APP [ARG ...]
          terminal start --plan-id GUID [--allow-same-host] [--operation-id GUID] [-d]
          terminal status --operation-id GUID
          terminal attach | detach | close --session-id GUID
        Without --cluster, use --peer CLUSTER/PEER for each target. start/status need only --cluster.
        Privilege: --privilege user (default), --admin, --system. No elevation fallback.
        Store PowerShell: use the userPath from terminal shells with --shell for a user session.
        -i: stdin; -t: PTY; -it: interactive PTY; -d: return on acceptance. Ctrl+] disconnects a PTY.
        --json: machine-readable output except interactive/PTY. Confirm a displayed target with --confirm VALUE.
        Exit: 0 success, 2 usage, 3 HTTP, 4 failed or not started, 5 pending or unknown, 6 offline, 130 interrupted.
        """;

    /// <summary>予約と開始は一度だけ送信します。待機中は元の操作 ID による照会だけを繰り返します。</summary>
    /// <returns>アプリの終了コードとは区別した管理 CLI の終了コードです。</returns>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        int separator = Array.IndexOf(args, "--");
        string help = "--help";
        int length = separator < 0 ? args.Length
                                   : separator;
        if (Array.IndexOf(args, help, 0, length) != -1)
        {
            await Console.Out.WriteLineAsync(Help, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        TerminalInvocation invocation;
        try
        {
            invocation = TerminalInvocation.Parse(args);
        }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or FormatException or OverflowException)
        {
            await Console.Error.WriteLineAsync("Invalid terminal arguments. Use terminal shells --url http://127.0.0.1:5081/ --peer cluster/peer or terminal --help. Use -- before an application and specify each peer once. Do not combine --json with PTY, open or attach.", cancellationToken).ConfigureAwait(false);
            return 2;
        }
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler cancel = (_, signal) =>
        {
            signal.Cancel = true;
            stop.Cancel();
        };

        Console.CancelKeyPress += cancel;
        try
        {
            return await SendAsync(invocation, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    /// <summary>指定 URL から得た接続先だけを使用し、通信断後に起動要求を作り直しません。</summary>
    /// <returns>取得できた結果、または未確認を表す終了コードです。</returns>
    private static async Task<int> SendAsync(TerminalInvocation invocation, CancellationToken cancellationToken = default)
    {
        TerminalCommand command = invocation.Command;
        bool sent = false;
        bool starts = command.Action is "exec" or "start";
        bool mutation = starts || command.Action is "open" or "attach" or "close" or "detach";
        try
        {
            if (starts)
            {
                await Console.Error.WriteLineAsync($"operationId={command.OperationId:D}", cancellationToken).ConfigureAwait(false);
            }
            using SocketsHttpHandler handler = new() { AllowAutoRedirect = false, UseProxy = false };
            using HttpClient client = new(handler) { BaseAddress = invocation.Address, Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 4096 };
            using HttpResponseMessage discovery = await client.GetAsync(new Uri("/client/terminal/local", UriKind.Relative), cancellationToken).ConfigureAwait(false);
            if (!discovery.IsSuccessStatusCode)
            {
                await Console.Error.WriteLineAsync($"Terminal unavailable at {invocation.Address} (HTTP {(int)discovery.StatusCode}).", cancellationToken).ConfigureAwait(false);
                return 3;
            }
            JsonElement root = await discovery.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
            Guid id = root.GetProperty("terminalEndpoint").GetGuid();
            string pipeName = "clutch-terminal-" + id.ToString("N");
            while (!cancellationToken.IsCancellationRequested)
            {
                TerminalReply reply = await ExchangeAsync(pipeName, command, () => sent = true, cancellationToken).ConfigureAwait(false);
                if (reply.Confirmation is string confirmation)
                {
                    if (!invocation.Json && command.Confirmation is null && !Console.IsInputRedirected)
                    {
                        await Console.Error.WriteLineAsync(reply.Data.GetRawText() + Environment.NewLine + "Continue? [yes/no]", cancellationToken).ConfigureAwait(false);
                        string yes = "yes";
                        if (string.Equals(await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false), yes, StringComparison.OrdinalIgnoreCase))
                        {
                            command = command with { Confirmation = confirmation };
                            sent = false;
                            continue;
                        }
                    }
                    await Console.Error.WriteLineAsync($"Confirm the displayed session with --confirm {confirmation}", cancellationToken).ConfigureAwait(false);
                }
                bool pty = reply.Stream is "pty";
                if (pty)
                {
                    return reply.Code;
                }
                bool stdin = reply.Stream is "stdin";
                if (!starts || invocation.Command.Detached || !stdin && !Pending(reply))
                {
                    return await PrintAsync(invocation, reply, cancellationToken).ConfigureAwait(false);
                }
                Guid operation = reply.Data.GetProperty("operationId").GetGuid();
                command = new("status", command.Cluster, [], false, [], "user", OperationId: operation);
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
            return 130;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Stopped waiting. The remote process may still be running.", CancellationToken.None).ConfigureAwait(false);
            return 130;
        }
        catch (Exception error) when (ConnectionFailure(error, sent && mutation) is { } failure)
        {
            await Console.Error.WriteLineAsync($"{invocation.Address} {failure.Message} ({error.GetType().Name})", CancellationToken.None).ConfigureAwait(false);
            return failure.Code;
        }
    }

    /// <summary>起動要求を送った後の通信断は、接続前の拒否と区別して再実行を防ぎます。</summary>
    /// <returns>通信に関する終了コードと案内です。対象外の例外は呼び出し元に伝えます。</returns>
    internal static (int Code, string Message)? ConnectionFailure(Exception error, bool mutationSent)
    {
        // Linux では別ユーザーの名前付きパイプへの接続が SocketException (EACCES) で拒否されます。
        // Windows のアクセス拒否と同様に扱い、パイプ名を含む例外の本文は表示しません。
        if (error is not (IOException or SocketException or InvalidDataException or HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or FormatException))
        {
            return null;
        }
        if (mutationSent)
        {
            return (5, "Result unconfirmed. Check the original operation or session; no automatic retry.");
        }
        if (error is UnauthorizedAccessException or SocketException { SocketErrorCode: SocketError.AccessDenied })
        {
            return (6, "Access denied. Use the same OS user as ClientHost and, on Windows, the same elevation level.");
        }
        return (6, "Unable to connect. Check the ClientHost URL, version and local account.");
    }

    /// <summary>確認した接続先に一回だけ要求を送り、入出力があれば同じ接続で処理します。</summary>
    /// <returns>この要求または対話の結果です。</returns>
    private static async Task<TerminalReply> ExchangeAsync(string name, TerminalCommand command, Action sending, CancellationToken cancellationToken = default)
    {
        using NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(10000, cancellationToken).ConfigureAwait(false);
        sending();
        await TerminalPackets.WriteAsync(pipe, command, TerminalPackets.RequestLimit, cancellationToken).ConfigureAwait(false);
        TerminalReply reply = await TerminalPackets.ReadAsync<TerminalReply>(pipe, TerminalPackets.ResponseLimit, cancellationToken).ConfigureAwait(false);
        switch (reply.Stream)
        {
            case "stdin":
                await PipeInputAsync(pipe, cancellationToken).ConfigureAwait(false);
                break;
            case "pty":
                int exit = await TerminalConsole.InteractAsync(pipe, command, reply.Data, cancellationToken).ConfigureAwait(false);
                return reply with { Code = exit };
        }
        return reply;
    }

    /// <summary>受付済みで実行中の操作に限り、結果を待ちます。</summary>
    /// <returns>実行中なら true。未確認の結果で再実行しません。</returns>
    private static bool Pending(TerminalReply reply)
    {
        string key = "outcome";
        return reply.Code == 5 && reply.Data.TryGetProperty(key, out JsonElement outcome) && outcome.GetString() is "running";
    }

    /// <summary>標準入力のバイト列を保持し、空のフレームで明示的に EOF を通知します。</summary>
    /// <returns>入力の送信完了です。</returns>
    private static async Task PipeInputAsync(Stream pipe, CancellationToken cancellationToken = default)
    {
        using Stream input = Console.OpenStandardInput();
        byte[] buffer = new byte[8192];
        int count;
        do
        {
            count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            await TerminalPackets.WriteAsync(pipe, buffer[..count], 16384, cancellationToken).ConfigureAwait(false);
        }
        while (count != 0);
    }

    /// <summary>JSON 利用時は操作 ID の通知や診断を標準出力へ混ぜません。</summary>
    /// <returns>操作の終了コードです。</returns>
    private static async Task<int> PrintAsync(TerminalInvocation invocation, TerminalReply reply, CancellationToken cancellationToken = default)
    {
        if (reply.Message is not null)
        {
            await Console.Error.WriteLineAsync(reply.Message, cancellationToken).ConfigureAwait(false);
        }
        bool plain = invocation.Command.Action is "exec" && !invocation.Command.Detached && !invocation.Json;
        string results = "results";
        if (plain && reply.Data.TryGetProperty(results, out JsonElement items) && items.GetArrayLength() == 1)
        {
            JsonElement result = items[0];
            await Console.Out.WriteAsync(result.GetProperty("stdout").GetString().AsMemory(), cancellationToken).ConfigureAwait(false);
            await Console.Error.WriteAsync(result.GetProperty("stderr").GetString().AsMemory(), cancellationToken).ConfigureAwait(false);
            await Console.Error.WriteLineAsync($"processExitCode={result.GetProperty("processExitCode")} {result.GetProperty("reason")} truncated={result.GetProperty("truncated")}", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            string text = invocation.Json ? reply.Data.GetRawText()
                                          : JsonSerializer.Serialize(reply.Data, display);
            await Console.Out.WriteLineAsync(text, cancellationToken).ConfigureAwait(false);
        }
        return reply.Code;
    }
}
