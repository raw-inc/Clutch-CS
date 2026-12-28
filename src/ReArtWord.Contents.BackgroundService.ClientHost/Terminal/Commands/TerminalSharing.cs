using System.Collections.Concurrent;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>Web と共通の端末を選び、確認した接続世代にだけ引継ぎ・解除・終了を適用します。</summary>
internal sealed class TerminalSharing(TerminalPeers peers)
{
    private readonly ConcurrentDictionary<Guid, (string Actor, Guid Owner)> attached = new();

    /// <summary>照会できなかったピアも理由を付けて返します。</summary>
    /// <returns>セッションの一覧と取得状況です。</returns>
    internal async Task<TerminalReply> ListAsync(TerminalCommand command, CancellationToken cancellationToken = default)
    {
        TerminalTarget[] targets = peers.Select(command).Targets;
        object[] rows = new object[targets.Length];
        int missing = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, targets.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (index, token) =>
        {
            TerminalTarget target = targets[index];
            try
            {
                TerminalSessionState[] sessions = await SessionsAsync(target, token).ConfigureAwait(false);
                rows[index] = new
                {
                    target,
                    confirmed = true,
                    sessions = sessions.Select(item => new
                    {
                        item.Session.SessionId,
                        application = item.Session.Shell,
                        item.Session.StartedAt,
                        item.Session.Exited,
                        item.Session.Elevated,
                        item.Session.System,
                        item.Principal,
                        connected = item.ConnectionId.HasValue,
                        item.ProcessExitCode,
                        item.FinishedAt,
                    }),
                };
            }
            catch (Exception exception) when (TerminalPeers.Unconfirmed(exception))
            {
                Interlocked.Increment(ref missing);
                rows[index] = new { target, confirmed = false, reason = target.Reason ?? "terminal.sessionsUnconfirmed", sessions = Array.Empty<object>() };
            }
        }).ConfigureAwait(false);
        int code = missing == 0 ? 0
                                : 5;
        return TerminalReply.Create(code, new { peers = rows });
    }

    /// <summary>既存のシェル候補からだけ選択し、実行権限は起動前に確定します。</summary>
    /// <returns>開始した端末と操作権です。</returns>
    internal async Task<TerminalView> OpenAsync(TerminalTarget target, string? shell, CancellationToken cancellationToken = default)
    {
        TerminalShell[] catalog = await peers.SendAsync<TerminalShell[]>(target, "terminal.shells", new { }, true, cancellationToken).ConfigureAwait(false);
        if (shell is not null)
        {
            bool elevated = target.Principal!.Privilege is not "user";
            if (elevated && TerminalShell.IsUserAlias(shell))
            {
                throw new ArgumentException("PowerShell app execution aliases require a user session. Choose an installed shell for administrator or SYSTEM sessions.");
            }
            TerminalShell[] candidates = catalog.Where(item => (!elevated || !TerminalShell.IsUserAlias(item.Path))
                && (string.Equals(item.Name, shell, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Path, shell, StringComparison.Ordinal))).ToArray();
            if (candidates.Length != 1)
            {
                throw new ArgumentException("Refresh terminal shells and select one absolute path. For Store PowerShell, check the user's app execution alias.");
            }
            shell = candidates[0].Path;
        }
        TerminalRequest request = new(Guid.NewGuid(), Guid.NewGuid(), Elevated: target.Principal!.Privilege is not "user", Shell: shell);
        return await peers.SendAsync<TerminalView>(target, "terminal.open", new TerminalOpen(request, target.Principal), false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>確認画面の対象が変わった場合、古い確認では終了も引継ぎも行いません。</summary>
    /// <returns>確認要求・処理結果、または接続する端末です。</returns>
    internal async Task<(TerminalReply? Reply, TerminalView? Session)> ControlAsync(TerminalTarget target, TerminalCommand command, string actor, CancellationToken cancellationToken = default)
    {
        TerminalSessionState? current = (await SessionsAsync(target, cancellationToken).ConfigureAwait(false)).SingleOrDefault(item => item.Session.SessionId == command.SessionId);
        if (current?.Principal is null)
        {
            throw new ArgumentException("Session unavailable. Run terminal list.");
        }
        TerminalView view = current.Session;
        bool detach = command.Action is "detach";
        bool close = command.Action is "close";
        if (detach && (!attached.TryGetValue(view.SessionId, out (string Actor, Guid Owner) holder) || holder.Owner != view.Owner || !string.Equals(actor, holder.Actor, StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException();
        }
        string privilege = detach ? current.Principal.Privilege
                                  : command.Privilege;
        TerminalTarget verified = await peers.AuthorizeAsync(target, privilege, true, cancellationToken).ConfigureAwait(false);
        if (verified.Principal != current.Principal)
        {
            throw new UnauthorizedAccessException();
        }
        var display = new
        {
            command.Action,
            target.ClusterId,
            target.PeerId,
            target.HostId,
            target.InstanceId,
            view.SessionId,
            application = view.Shell,
            view.StartedAt,
            current.Principal,
            connected = current.ConnectionId.HasValue,
        };

        string fingerprint = ContractJson.Hash(new { display, view.Owner, current.ConnectionId, actor });
        if ((close || !detach && current.ConnectionId.HasValue || command.Confirmation is not null)
            && !string.Equals(command.Confirmation, fingerprint, StringComparison.Ordinal))
        {
            return (TerminalReply.Create(4, new { session = display, confirmation = fingerprint }, "Confirm this session before continuing.", confirmation: fingerprint), null);
        }
        TerminalControl control = new(view.SessionId, view.StartedAt, view.Owner, current.ConnectionId, Guid.NewGuid(), command.Action, current.Principal);
        if (close)
        {
            _ = await peers.SendAsync<bool>(target, "terminal.control", control, false, cancellationToken).ConfigureAwait(false);
            return (TerminalReply.Create(0, display), null);
        }
        TerminalView claimed = await peers.SendAsync<TerminalView>(target, "terminal.control", control, false, cancellationToken).ConfigureAwait(false);
        if (detach)
        {
            return (TerminalReply.Create(0, display), null);
        }
        return (null, claimed);
    }

    /// <summary>チケットを一度だけ取得し、Web と同じ入出力・履歴・連番の接続に中継します。</summary>
    /// <returns>接続終了です。表示側の切断ではプロセスを停止しません。</returns>
    // 抑制理由: 一方の終了後、finally でもう一方を取り消して両方向の終了を待ちます。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025", Justification = "両方の転送を回収した後にストリームを閉じます。")]
    internal async Task RelayAsync(Stream pipe, TerminalTarget target, Guid sessionId, Guid owner, Guid? operationId, string application, string actor, CancellationToken cancellationToken = default)
    {
        TerminalAttachRequest request = new(sessionId, owner, Guid.NewGuid());
        TerminalTicket ticket = await peers.SendAsync<TerminalTicket>(target, "terminal.attach", request, false, cancellationToken).ConfigureAwait(false);
        using System.Net.Sockets.TcpClient client = await peers.ConnectAsync(target, ticket, cancellationToken).ConfigureAwait(false);
        using System.Net.Sockets.NetworkStream stream = client.GetStream();
        attached[sessionId] = (actor, owner);
        try
        {
            TerminalReply reply = TerminalReply.Create(0, new { target, sessionId, operationId, application }, stream: "pty");
            await TerminalPackets.WriteAsync(pipe, reply, TerminalPackets.ResponseLimit, cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task output = stream.CopyToAsync(pipe, linked.Token);
            Task input = pipe.CopyToAsync(stream, linked.Token);
            try
            {
                await Task.WhenAny(output, input).ConfigureAwait(false);
            }
            finally
            {
                await linked.CancelAsync().ConfigureAwait(false);

                // 中継開始後は制御応答を重ねて書かず、終了フレームの後でパイプを閉じます。
                await Task.WhenAll(output, input).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            attached.TryRemove(new KeyValuePair<Guid, (string, Guid)>(sessionId, (actor, owner)));
        }
    }

    /// <summary>引継ぎの判断には一覧のキャッシュではなく最新の接続世代を使います。</summary>
    /// <returns>現在のセッションです。</returns>
    private Task<TerminalSessionState[]> SessionsAsync(TerminalTarget target, CancellationToken cancellationToken = default)
        => peers.SendAsync<TerminalSessionState[]>(target, "terminal.sessions", new { }, true, cancellationToken);
}
