using System.Globalization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Observers;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>利用者が指定した接続先と、ClientHost に渡す端末操作を分けます。</summary>
/// <param name="Address">起動済み ClientHost のルート URL。</param>
/// <param name="Command">操作と対象。</param>
/// <param name="Json">標準出力を JSON に限定するか。</param>
public sealed record TerminalInvocation(Uri Address, TerminalCommand Command, bool Json)
{
    /// <summary>既存コマンドのオプション値やアプリの引数をコマンド名と取り違えません。</summary>
    /// <returns>コマンド位置が terminal のときだけ true。</returns>
    public static bool IsTerminal(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--url": case "--cluster": case "--peer": case "--exclude-peer":
                case "--display-name": case "--timeout": case "--parallel": case "--expect-count":
                case "--session-id": case "--operation-id": case "--plan-id": case "--shell": case "--cwd":
                case "--privilege": case "--confirm":
                    index++;
                    break;
                case "--all-peers": case "--json": case "-i": case "-t": case "-it": case "-ti":
                case "-d": case "--allow-same-host": case "--admin": case "--system":
                    break;
                default:
                    return string.Equals(args[index], "terminal", StringComparison.Ordinal);
            }
        }
        return false;
    }

    /// <summary>区切り以降を一切解析せず、アプリ固有のオプションと空文字を維持します。</summary>
    /// <returns>ローカルで検証した一回の操作です。</returns>
    public static TerminalInvocation Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int split = Array.IndexOf(args, "--");
        int end = split < 0 ? args.Length
                            : split;
        List<string> words = [], peers = [], excluded = [];
        Dictionary<string, string> options = new(StringComparer.Ordinal);
        for (int index = 0; index < end; index++)
        {
            string name = args[index];
            switch (name)
            {
                case "-it": case "-ti": options.Add("-i", ""); options.Add("-t", ""); break;
                case "--all-peers": case "--json": case "-i": case "-t": case "-d": case "--allow-same-host":
                    options.Add(name, "");
                    break;
                case "--admin": options.Add("--privilege", "admin"); break;
                case "--system": options.Add("--privilege", "system"); break;
                case "--peer": peers.Add(Value(ref index)); break;
                case "--exclude-peer": excluded.Add(Value(ref index)); break;
                case "--url": case "--cluster": case "--operation-id": case "--plan-id": case "--session-id":
                case "--shell": case "--cwd": case "--expect-count": case "--parallel": case "--timeout":
                case "--privilege": case "--confirm":
                    options.Add(name, Value(ref index));
                    break;
                default: words.Add(name); break;
            }
        }
        bool terminal = words is ["terminal", _];
        if (!terminal)
        {
            throw new ArgumentException("Use terminal <action> --help.", nameof(args));
        }
        string action = words[1];
        bool all = options.ContainsKey("--all-peers");
        bool json = options.ContainsKey("--json");
        bool tty = options.ContainsKey("-t");
        bool input = options.ContainsKey("-i");
        bool detached = options.ContainsKey("-d");
        ValidateOptions(action, options.Keys, split, json, tty, input, detached);
        string cluster = ResolveNames(options.GetValueOrDefault("--cluster"), peers);
        TerminalApplication? app = null;
        if (0 <= split)
        {
            if (args.Length <= split + 1)
            {
                throw new ArgumentException("Specify the application after --.", nameof(args));
            }
            app = new(args[split + 1], args[(split + 2)..], options.GetValueOrDefault("--cwd"), input, tty, Number("--timeout"));
        }
        Guid? operation = Identifier("--operation-id");
        bool start = action is "exec" or "start";
        if (start)
        {
            operation ??= Guid.NewGuid();
        }
        TerminalCommand command = new(action, cluster, peers, all, excluded, options.GetValueOrDefault("--privilege") ?? "user",
            app, options.GetValueOrDefault("--shell"), Identifier("--session-id"), Identifier("--plan-id"), operation,
            Number("--expect-count"), Number("--parallel") ?? 1, options.ContainsKey("--allow-same-host"), detached, options.GetValueOrDefault("--confirm"));
        TerminalSelection.Validate(command);
        return new(ManagementAddress.Parse(options["--url"]), command, json);

        string Value(ref int index)
        {
            if (end <= ++index)
            {
                throw new ArgumentException("Option value required.", nameof(args));
            }
            string text = args[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            return text;
        }

        Guid? Identifier(string key)
        {
            if (!options.TryGetValue(key, out string? item))
            {
                return null;
            }
            Guid id = Guid.Parse(item);
            ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
            return id;
        }

        int? Number(string key)
        {
            if (options.TryGetValue(key, out string? item))
            {
                return int.Parse(item, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            return null;
        }
    }

    /// <summary>クラスターを明示した場合、スラッシュもピア名の一部として扱います。</summary>
    /// <returns>全対象に共通するクラスターです。</returns>
    private static string ResolveNames(string? cluster, List<string> peers)
    {
        if (cluster is not null)
        {
            return cluster;
        }
        for (int index = 0; index < peers.Count; index++)
        {
            string[] parts = peers[index].Split('/');
            bool incomplete = parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]);
            if (incomplete
                || cluster is not null && !string.Equals(cluster, parts[0], StringComparison.Ordinal))
            {
                throw new ArgumentException("Specify --peer cluster/peer for every target in the same cluster.", nameof(peers));
            }
            cluster = parts[0];
            peers[index] = parts[1];
        }
        return cluster ?? throw new ArgumentException("Specify --cluster and targets.");
    }

    /// <summary>確認済み計画の変更や、対話画面と JSON の混在を送信前に拒否します。</summary>
    private static void ValidateOptions(string action, IEnumerable<string> keys, int split, bool json, bool tty, bool input, bool detached)
    {
        string[] extra = action switch
        {
            "targets" or "list" => ["--all-peers"],
            "capabilities" or "shells" => [],
            "open" => ["--shell", "--privilege"],
            "exec" => ["--cwd", "-i", "-t", "-d", "--operation-id", "--timeout", "--privilege"],
            "preview" => ["--cwd", "--all-peers", "--parallel", "--timeout", "--expect-count", "--privilege"],
            "start" => ["--plan-id", "--operation-id", "--allow-same-host", "-d"],
            "status" => ["--operation-id"],
            "attach" or "close" => ["--session-id", "--confirm", "--privilege"],
            "detach" => ["--session-id"],
            _ => throw new ArgumentException("Unknown terminal command.", nameof(action)),
        };
        bool app = action is "exec" or "preview";
        bool interactive = tty || action is "open" or "attach";
        string[] common = ["--url", "--cluster", "--json", .. extra];
        if (app != (0 <= split) || json && interactive || detached && (tty || input)
            || keys.Except(common, StringComparer.Ordinal).Any())
        {
            throw new ArgumentException("Invalid terminal options. Use -- before the application; do not combine PTY with --json or -d.");
        }
    }
}
