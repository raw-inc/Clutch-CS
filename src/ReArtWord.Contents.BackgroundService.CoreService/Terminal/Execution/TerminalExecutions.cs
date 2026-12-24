using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.CoreService.Hosting;
using ReArtWord.Contents.BackgroundService.CoreService.Management;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Loading;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>直接起動の受付を永続化し、操作の再照会を新しい起動と区別します。</summary>
internal sealed class TerminalExecutions(TerminalService sessions, CommonConfiguration configuration, SessionFailureBoundary failures) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid, Work> active = [];
    private readonly CancellationTokenSource lifetime = new();

    /// <summary>コマンド本体と接続許可を通常の管理履歴に残さず、専用の受付記録で重複を防ぎます。</summary>
    internal void Register(ManagementRegistry registry)
    {
        registry.Transient("terminal.execute", async (value, token) => await LaunchAsync(ManagementRegistry.Body<TerminalLaunch>(value), token).ConfigureAwait(false));
        registry.Read("terminal.result", async (value, token) => await ReadAsync(ManagementRegistry.Body<TerminalRunKey>(value), token).ConfigureAwait(false));
    }

    /// <summary>受付は RequestId 単位で一度だけです。再起動をまたいで結果を失っても再実行しません。</summary>
    /// <returns>実プロセスの起動結果、または同一要求の既存状態です。</returns>
    internal async Task<TerminalStarted> LaunchAsync(TerminalLaunch launch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launch.Key);
        ArgumentNullException.ThrowIfNull(launch.Principal);
        ArgumentNullException.ThrowIfNull(launch.Application);
        TerminalRunKey key = launch.Key;
        ArgumentException.ThrowIfNullOrWhiteSpace(launch.Operator);
        launch.Application.Validate();
        if (key.RequestId == Guid.Empty || key.OperationId == Guid.Empty || key.Permit == Guid.Empty)
        {
            throw new ManagementInputException("Terminal request ID required.");
        }
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            string path = PathFor(key);
            string fingerprint = ContractJson.Hash(launch);
            if (File.Exists(path))
            {
                Receipt receipt = TerminalFiles.Read<Receipt>(path);
                if (!string.Equals(receipt.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException();
                }
                return new(Current(key, receipt));
            }
            Expire();
            TerminalAccess access = await sessions.AccessAsync(cancellationToken).ConfigureAwait(false);
            if (launch.Principal != access.Select(launch.Principal.Privilege) || !access.Direct || launch.Application.Pty && !access.Pty)
            {
                return new(new("notStarted", Reason: "terminal.privilegeChanged"));
            }

            // 出力の保持上限で新規の起動を妨げないよう、最も古く終了した一件の本文だけを解放します。
            if (128 <= active.Count)
            {
                Guid oldest = active.Where(entry => entry.Value.Finished.HasValue).OrderBy(entry => entry.Value.Finished).FirstOrDefault().Key;
                active.Remove(oldest);
            }
            if (128 <= active.Count)
            {
                return new(new("notStarted", Reason: "terminal.capacity"));
            }
            Receipt record = new(key.RequestId, key.OperationId, ContractJson.Hash(key), fingerprint, launch.Operator, launch.Principal,
                configuration.Cluster.Id, configuration.Cluster.PeerId, DateTimeOffset.UtcNow, new("unknown", Reason: "terminal.startUnconfirmed"));
            TerminalFiles.Write(path, record);
            Work work = new();
            active.Add(key.RequestId, work);
            try
            {
                TerminalStarted started = await StartAsync(launch, work, lifetime.Token).ConfigureAwait(false);
                work.Completion = failures.RunAsync(() => CommitAsync(work, record, path), "Terminal", key.RequestId, "result", lifetime.Token);
                return started;
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
            {
                string reason = exception switch
                {
                    FileNotFoundException => "application.notFound",
                    DirectoryNotFoundException => "directory.notFound",
                    UnauthorizedAccessException => "application.accessDenied",
                    _ => "application.startFailed",
                };
                TerminalCompletion failure = new("notStarted", Reason: reason);
                if (exception is OperationCanceledException or EndOfStreamException)
                {
                    failure = new("unknown", Reason: "terminal.startUnconfirmed");
                }
                work.Set(failure);
                TerminalFiles.Write(path, record with { Result = failure }, true);
                return new(failure);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>プロセスと入力受付の寿命を呼出元の接続から切り離します。</summary>
    /// <returns>初回の接続に限って使用できる入力許可です。</returns>
    // 抑制理由: 起動したプロセスと入力受付は ObserveAsync が終了時にまとめて破棄します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "所有権を実行監視へ移し、起動失敗時は finally で回収します。"),
     SuppressMessage("Reliability", "CA2025", Justification = "ObserveAsync がプロセスと入力受付を所有し、完了後に両方を解放します。")]
    private async Task<TerminalStarted> StartAsync(TerminalLaunch launch, Work work, CancellationToken cancellationToken = default)
    {
        if (launch.Application.Pty)
        {
            TerminalView view = await sessions.LaunchAsync(launch, cancellationToken).ConfigureAwait(false);
            work.Set(new("running", SessionId: view.SessionId));
            work.Observation = sessions.ObserveAsync(view.SessionId, launch.Application.TimeoutSeconds, cancellationToken);
            return new(work.Result, Owner: view.Owner);
        }
        TerminalStdin? input = null;
        try
        {
            if (launch.Application.Input)
            {
                input = new(configuration.Cluster.BindAddress);
            }
            Process process = await TerminalLauncher.StartAsync(launch, cancellationToken).ConfigureAwait(false);
            work.Observation = TerminalProcess.ObserveAsync(process, input, launch.Application.TimeoutSeconds, cancellationToken);
            TerminalTicket? ticket = input?.Ticket;
            input = null;
            return new(work.Result, ticket);
        }
        finally
        {
            using TerminalStdin? abandoned = input;
        }
    }

    /// <summary>永続化するのは終了情報だけです。出力本文はメモリの保持期限内だけ参照できます。</summary>
    /// <returns>出力と終了を確認した後の記録完了です。</returns>
    private static async Task CommitAsync(Work work, Receipt record, string path, CancellationToken cancellationToken = default)
    {
        TerminalCompletion result = new("unknown", Reason: "process.exitUnconfirmed");
        try
        {
            result = await work.Observation.ConfigureAwait(false);
        }
        finally
        {
            work.Set(result);
            TerminalCompletion summary = result with { Stdout = null, Stderr = null, Truncated = result.Truncated || result.Stdout is not null || result.Stderr is not null };
            TerminalFiles.Write(path, record with { Result = summary }, true);
        }
    }

    /// <summary>操作に付与した許可と結び付く既存結果だけを返します。</summary>
    /// <returns>取得済みの結果、または確認不能の理由です。</returns>
    internal async Task<TerminalCompletion> ReadAsync(TerminalRunKey key, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Expire();
            string path = PathFor(key);
            return File.Exists(path) ? Current(key, TerminalFiles.Read<Receipt>(path))
                                     : new("unknown", Reason: "terminal.receiptMissing");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>推測可能な操作 ID だけで他の利用者の出力を参照することを防ぎます。</summary>
    /// <returns>期限内の出力または本文を除いた確定結果です。</returns>
    private TerminalCompletion Current(TerminalRunKey key, Receipt receipt)
    {
        if (!string.Equals(receipt.Access, ContractJson.Hash(key), StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException();
        }
        return active.TryGetValue(key.RequestId, out Work? work) ? work.Result
                                                                 : receipt.Result;
    }

    /// <summary>操作履歴は残し、終了した出力だけを 1 時間で解放します。</summary>
    private void Expire()
    {
        foreach (Guid id in active.Where(entry => entry.Value.Expired).Select(entry => entry.Key).ToArray())
        {
            active.Remove(id);
        }
    }

    /// <summary>現在の Core のデータ領域にだけ受付を記録します。</summary>
    /// <returns>要求ごとの保存先です。</returns>
    private string PathFor(TerminalRunKey key)
        => Path.Combine(TerminalFiles.Root(configuration.DataDirectory), key.RequestId.ToString("N") + ".json");

    /// <summary>定期的に出力を解放し、停止時には直接起動した処理の終了を待ちます。</summary>
    /// <returns>監視の終了です。</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await gate.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    Expire();
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(active.Values.Select(work => work.Completion)).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>共通の実行管理資源を解放します。</summary>
    public override void Dispose()
    {
        base.Dispose();
        lifetime.Dispose();
        gate.Dispose();
    }

    /// <summary>要求の照合と結果確認に必要な情報だけを残します。</summary>
    private sealed record Receipt(Guid RequestId, Guid OperationId, string Access, string Fingerprint, string Operator,
        TerminalPrincipal Principal, string Cluster, string Peer, DateTimeOffset AcceptedAt, TerminalCompletion Result);

    /// <summary>実行中の一件と、終了後に一時保持する出力です。</summary>
    private sealed class Work
    {
        private TerminalCompletion result = new("running");
        private long? ended;
        internal TerminalCompletion Result => Volatile.Read(ref result);
        internal Task<TerminalCompletion> Observation
        {
            get; set;
        } = Task.FromResult(new TerminalCompletion("unknown"));

        internal Task Completion
        {
            get; set;
        } = Task.CompletedTask;

        internal long? Finished => Completion.IsCompleted ? ended
                                                          : null;
        internal bool Expired => Completion.IsCompleted && ended is long time && TimeSpan.FromHours(1) <= Stopwatch.GetElapsedTime(time);

        /// <summary>終了した時点から出力の保持時間を計ります。</summary>
        internal void Set(TerminalCompletion value)
        {
            string running = "running";
            if (!string.Equals(value.Outcome, running, StringComparison.Ordinal))
            {
                ended = Stopwatch.GetTimestamp();
            }
            Volatile.Write(ref result, value);
        }
    }
}
