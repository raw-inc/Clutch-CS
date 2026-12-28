using System.Diagnostics.CodeAnalysis;
using Porta.Pty;
using ReArtWord.Contents.BackgroundService.Contracts.Management;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.CoreService.Management;
using ReArtWord.Contents.BackgroundService.CoreService.Hosting;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal;

/// <summary>ピアの共有PTYセッションを上限付きで所有します。</summary>
internal sealed class TerminalService(ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Loading.CommonConfiguration configuration,
    ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.IDurableRepository repository, SessionFailureBoundary failures) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly TerminalSettingsStore settings = new(repository, configuration.Cluster.PeerId);
    private readonly Dictionary<Guid, TerminalSession> sessions = [];
    private readonly SemaphoreSlim changes = new(1, 1);
    private readonly TerminalShellCatalog shellCatalog = new(TerminalShellDiscovery.Discover());
    private bool stopping;

    /// <summary>作成・引継ぎ・終了は永続受付、入力は連番付き一時操作として登録します。</summary>
    internal void Register(ManagementRegistry registry)
    {
        registry.Transient("terminal.open", async (value, token) =>
        {
            TerminalOpen open = ManagementRegistry.Body<TerminalOpen>(value);
            return await StartAsync(open.Session, null, open.Principal, token).ConfigureAwait(false);
        });

        registry.Read("terminal.access", async (_, token) => await AccessAsync(token).ConfigureAwait(false));
        registry.Read("terminal.sessions", async (_, token) => await StatesAsync(token).ConfigureAwait(false));
        registry.Transient("terminal.control", (value, token) => ControlAsync(ManagementRegistry.Body<TerminalControl>(value), token));
        registry.Read("terminal.list", async (_, token) => await ListAsync(token).ConfigureAwait(false));
        registry.Read("terminal.shells", async (_, token) => await ShellsAsync(token).ConfigureAwait(false));
        registry.Read("terminal.capabilities", async (_, token) =>
        {
            TerminalSettings current = await settings.ReadAsync(token).ConfigureAwait(false);
            TerminalCapabilities available = TerminalIdentity.Capabilities(current.StrictUserToken);
            if (OperatingSystem.IsWindows())
            {
                available = available with { Settings = current };
            }
            return available;
        });

        registry.Write("terminal.settings.save", async (value, token) =>
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new InvalidOperationException("Windows token settings are not available on this Core.");
            }
            return await settings.SaveAsync(ManagementRegistry.Body<TerminalSettings>(value), token).ConfigureAwait(false);
        });

        registry.Transient("terminal.attach", async (value, token) => await AttachAsync(ManagementRegistry.Body<TerminalAttachRequest>(value), token).ConfigureAwait(false));
        registry.Write("terminal.create", async (value, token) => await CreateAsync(ManagementRegistry.Body<TerminalRequest>(value), token).ConfigureAwait(false));
        registry.Write("terminal.claim", (value, token) => OperateAsync("claim", ManagementRegistry.Body<TerminalRequest>(value), token));
        registry.Write("terminal.close", (value, token) => OperateAsync("close", ManagementRegistry.Body<TerminalRequest>(value), token));
        registry.Read("terminal.read", (value, token) => OperateAsync("read", ManagementRegistry.Body<TerminalRequest>(value), token));
        registry.Transient("terminal.input", (value, token) => OperateAsync("input", ManagementRegistry.Body<TerminalRequest>(value), token));
    }

    /// <summary>共有PTYを維持したまま、その所有者の表示接続を開きます。</summary>
    /// <returns>一回限りの接続許可です。</returns>
    private async Task<TerminalTicket> AttachAsync(TerminalAttachRequest request, CancellationToken cancellationToken = default)
    {
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await sessions[request.SessionId].AttachAsync(configuration.Cluster.BindAddress, request, cancellationToken).ConfigureAwait(false);
        }

        finally
        {
            changes.Release();
        }
    }

    /// <summary>ログオンユーザーやストアの更新に追従するため、個人用の起動口だけを照会のたびに確認します。</summary>
    /// <returns>現在選択できるシェルです。</returns>
    private async Task<IReadOnlyList<TerminalShell>> ShellsAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return shellCatalog.Shells;
        }
        TerminalSettings current = await settings.ReadAsync(cancellationToken).ConfigureAwait(false);
        return shellCatalog.ForUser(WindowsPowerShellAlias.Find(current.StrictUserToken));
    }

    /// <summary>保存済みのトークン方針を適用して権限を調べます。</summary>
    /// <returns>接続先の実行ユーザーと利用可否です。</returns>
    internal async Task<TerminalAccess> AccessAsync(CancellationToken cancellationToken = default)
        => TerminalIdentity.Inspect((await settings.ReadAsync(cancellationToken).ConfigureAwait(false)).StrictUserToken);

    /// <summary>接続世代とプロセスの終了結果を分けて取得します。</summary>
    /// <returns>既存の Web セッションを含む一覧です。</returns>
    internal async Task<TerminalSessionState[]> StatesAsync(CancellationToken cancellationToken = default)
    {
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return sessions.Values.Select(session => session.State).ToArray();
        }
        finally
        {
            changes.Release();
        }
    }

    /// <summary>端末の参照だけを排他区間で確保し、他の端末を待たせずに終了を追跡します。</summary>
    /// <returns>元のアプリの終了結果です。</returns>
    internal async Task<TerminalCompletion> ObserveAsync(Guid id, int? seconds, CancellationToken cancellationToken = default)
    {
        ValueTask<TerminalCompletion> completion;
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            completion = sessions[id].ObserveAsync(seconds, cancellationToken);
        }
        finally
        {
            changes.Release();
        }
        return await completion.ConfigureAwait(false);
    }

    /// <summary>共有セッションに直接起動したアプリを登録します。</summary>
    /// <returns>作成された端末の識別子と所有者です。</returns>
    internal Task<TerminalView> LaunchAsync(TerminalLaunch launch, CancellationToken cancellationToken = default)
        => StartAsync(new(launch.Key.RequestId, Guid.NewGuid(), Elevated: launch.Principal.Privilege is not "user"), launch, launch.Principal, cancellationToken);

    /// <summary>同じ作成IDは二つのシェルを起動しません。</summary>
    /// <returns>作成した端末です。</returns>
    internal Task<TerminalView> CreateAsync(TerminalRequest request, CancellationToken cancellationToken = default)
        => StartAsync(request, null, null, cancellationToken);

    /// <summary>シェルだけを候補一覧から選び、直接起動の引数はシェルへ渡しません。</summary>
    /// <returns>作成した端末です。</returns>
    // 抑制理由: 作成したPTYとセッションの所有権を辞書へ渡し、終了時とHost停止時に回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "セッションの所有権を辞書へ移動します。")]
    private async Task<TerminalView> StartAsync(TerminalRequest request, TerminalLaunch? launch, TerminalPrincipal? expected, CancellationToken cancellationToken = default)
    {
        if (request.SessionId == Guid.Empty || request.Owner == Guid.Empty)
        {
            throw new ArgumentException("Session and owner are required.", nameof(request));
        }

        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stopping)
            {
                throw new ManagementInputException("Core is stopping.");
            }
            if (sessions.TryGetValue(request.SessionId, out TerminalSession? existing))
            {
                // 再照会では新しいユーザーの登録で既存セッションを解釈し直しません。
                string previous = existing.View.Shell;
                string? originalAlias = TerminalShell.IsUserAlias(previous) ? previous
                                                                            : null;
                if (launch is not null || existing.Direct || existing.View.Elevated != request.Elevated
                    || !string.Equals(previous, shellCatalog.Resolve(request.Shell, originalAlias), StringComparison.Ordinal))
                {
                    throw new ArgumentException("The session ID already belongs to a different shell or privilege.", nameof(request));
                }
                return existing.View;
            }

            if (16 <= sessions.Count)
            {
                throw new InvalidOperationException("Close an existing terminal first (maximum 16).");
            }

            TerminalSettings current = await settings.ReadAsync(cancellationToken).ConfigureAwait(false);
            TerminalAccess access = TerminalIdentity.Inspect(current.StrictUserToken);
            TerminalPrincipal? principal = request.Elevated ? access.Administrator
                                                            : access.User;
            if (principal is null || expected is not null && principal != expected)
            {
                throw new UnauthorizedAccessException();
            }

            // exec / preview は利用者が明示したプログラムをそのまま実行し、シェル選択とは分けます。
            string shell = launch?.Application.Executable ?? shellCatalog.SelectShell(request, principal);
            IPtyConnection process;
            bool system;
            if (launch is null)
            {
                (process, system) = await TerminalStartup.SpawnAsync(TerminalStartup.ShellOptions(shell), request.Elevated, current.StrictUserToken, principal.Identity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                process = await Execution.TerminalLauncher.StartPtyAsync(launch, cancellationToken).ConfigureAwait(false);
                system = principal.Privilege is "system";
            }
            TerminalSession session = new(process, request.SessionId, shell, request.Owner, failures, request.Elevated, system, principal, launch is not null);
            sessions.Add(request.SessionId, session);
            return session.View;
        }

        finally
        {
            changes.Release();
        }
    }

    /// <summary>共有セッション一覧を不変の値で返します。</summary>
    /// <returns>最大16件の状態です。</returns>
    internal async Task<TerminalView[]> ListAsync(CancellationToken cancellationToken = default)
    {
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return sessions.Values.Select(session => session.View).ToArray();
        }

        finally
        {
            changes.Release();
        }
    }

    /// <summary>引継ぎ・解除・終了では、確認画面を開いた後に交代した所有者を保護します。</summary>
    /// <returns>操作後の状態です。</returns>
    private Task<object?> ControlAsync(TerminalControl control, CancellationToken cancellationToken = default)
    {
        string action = control.Action switch
        {
            "attach" or "detach" => "claim",
            "close" => "close",
            _ => throw new ManagementInputException("Invalid terminal action."),
        };
        return ApplyAsync(action, new(control.SessionId, control.Owner), control, cancellationToken);
    }

    /// <summary>従来の Web からの操作を同じ端末に適用します。</summary>
    /// <returns>操作後の状態です。</returns>
    internal Task<object?> OperateAsync(string operation, TerminalRequest request, CancellationToken cancellationToken = default)
        => ApplyAsync(operation, request, null, cancellationToken);

    /// <summary>削除とI/Oが競合しないよう所有寿命を維持します。</summary>
    /// <returns>操作の確認結果です。</returns>
    // 抑制理由: 辞書が所有するセッションを借用し、明示終了の場合だけ取り外して解放します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "辞書の所有資源を操作の間だけ借用します。"),
     SuppressMessage("SourceQuality", "RAW140", Justification = "辞書から取り外したセッションを明示終了します。")]
    private async Task<object?> ApplyAsync(string operation, TerminalRequest request, TerminalControl? control, CancellationToken cancellationToken = default)
    {
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TerminalSession session = sessions[request.SessionId];
            if (control is not null)
            {
                TerminalSessionState state = session.State;
                if (state.Session.StartedAt != control.StartedAt || state.Session.Owner != control.ExpectedOwner || state.ConnectionId != control.ConnectionId
                    || control.Principal != state.Principal || (await AccessAsync(cancellationToken).ConfigureAwait(false)).Select(control.Principal.Privilege) != control.Principal)
                {
                    throw new UnauthorizedAccessException();
                }
            }
            switch (operation)
            {
                case "read": return session.Read(request.Offset);
                case "input": return await session.InputAsync(request, cancellationToken).ConfigureAwait(false);
                case "claim": return await session.ClaimAsync(request.Owner, cancellationToken).ConfigureAwait(false);
                case "close":
                    sessions.Remove(request.SessionId);
                    await session.DisposeAsync().ConfigureAwait(false);
                    return true;
                default: throw new ArgumentException("Unknown terminal operation.", nameof(operation));
            }
        }

        finally
        {
            changes.Release();
        }
    }

    /// <summary>古い終了済みセッションを回収し、稼働中のシェルは明示終了まで維持します。</summary>
    /// <returns>Host停止までの回収処理です。</returns>
    // 抑制理由: 上限寿命とHost停止時に辞書で保持した非同期資源をすべて回収します。
    [SuppressMessage("SourceQuality", "RAW141", Justification = "辞書から取り外す資源を保持します。"),
     SuppressMessage("SourceQuality", "RAW140", Justification = "保持していたセッションを期限またはHost停止で解放します。")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await changes.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    foreach (Guid id in sessions.Where(item => item.Value.View.Exited && TimeSpan.FromHours(1) < DateTimeOffset.UtcNow - item.Value.View.StartedAt).Select(item => item.Key).ToArray())
                    {
                        TerminalSession session = sessions[id];
                        sessions.Remove(id);
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                }

                finally
                {
                    changes.Release();
                }
            }
        }

        finally
        {
            await CloseSessionsAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>監視タスクの開始前に停止しても、所有する全接続を回収します。</summary>
    /// <returns>受付停止とセッションの解放完了です。</returns>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // .NET 10では監視が始まらずfinallyも通らない停止があるため、ここでも回収します。
        await CloseSessionsAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>通常終了と起動取消のどちらからも、所有セッションを一度だけ解放します。</summary>
    /// <returns>接続と受付の停止完了です。</returns>
    private async Task CloseSessionsAsync(CancellationToken cancellationToken = default)
    {
        await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            stopping = true;
            foreach (TerminalSession session in sessions.Values)
            {
                await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = session.ConfigureAwait(false);
            }

            sessions.Clear();
        }

        finally
        {
            changes.Release();
        }
    }

    /// <summary>Hostによる停止完了後に同期資源を解放します。</summary>
    public override void Dispose()
    {
        base.Dispose();
        changes.Dispose();
    }
}
