using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>ローカルで認証した利用者の要求を、起動済み ClientHost の監視経路だけに渡します。</summary>
internal sealed class TerminalEndpoint(TerminalPeers peers, TerminalSharing sharing, TerminalBatches batches, ClientHostOptions options)
{
    private readonly Lock audit = new();

    /// <summary>一接続につき一件の操作を受け付けます。</summary>
    /// <returns>応答と端末中継の終了です。</returns>
    internal async Task ServeAsync(Stream pipe, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        admission.CancelAfter(TimeSpan.FromSeconds(15));
        TerminalCommand command = await TerminalPackets.ReadAsync<TerminalCommand>(pipe, TerminalPackets.RequestLimit, admission.Token).ConfigureAwait(false);
        string actor = Operator();
        TerminalReply? reply;
        try
        {
            TerminalSelection.Validate(command);
            reply = await HandleAsync(command, actor, pipe, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException error)
        {
            reply = Error(2, error.Message);
        }
        catch (UnauthorizedAccessException)
        {
            reply = Error(4, "Permission or session ownership changed. Check terminal capabilities and terminal list.");
        }
        catch (FileNotFoundException)
        {
            reply = Error(5, "No local receipt. Check the original ClientHost, cluster and operation ID. Do not replay.");
        }
        catch (Exception error) when (TerminalPeers.Unconfirmed(error))
        {
            reply = Error(5, "Peer unavailable, changed or unsupported. Check terminal targets and capabilities. No automatic retry.");
        }
        if (reply is not null)
        {
            Record(command, actor, reply.Code, reply.Data);
            await TerminalPackets.WriteAsync(pipe, reply, TerminalPackets.ResponseLimit, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>処理中の入力・出力は監査情報や応答の再送対象にしません。</summary>
    /// <returns>中継で応答を送信した場合は null、それ以外は結果です。</returns>
    private async Task<TerminalReply?> HandleAsync(TerminalCommand command, string actor, Stream pipe, CancellationToken cancellationToken = default)
    {
        switch (command.Action)
        {
            case "targets":
                (int detected, TerminalTarget[] selected) = peers.Select(command);
                int code = selected.Any(item => item.Reason is not null) ? 4
                                                                         : 0;
                return TerminalReply.Create(code, new
                {
                    detected,
                    targets = selected.Select(target => new
                    {
                        target.ClusterId,
                        target.PeerId,
                        target.InstanceId,
                        target.HostId,
                        target.ObservedAt,
                        target.Status,
                        target.Route,
                        target.Reason,
                        arguments = new[] { "--cluster", target.ClusterId, "--peer", target.PeerId },
                    }),
                });
            case "list":
                return await sharing.ListAsync(command, cancellationToken).ConfigureAwait(false);
            case "preview":
                return await batches.PreviewAsync(command, actor, cancellationToken).ConfigureAwait(false);
            case "start":
                return await batches.StartAsync(command, actor, cancellationToken).ConfigureAwait(false);
            case "status":
                return await batches.StatusAsync(command.OperationId!.Value, command.Cluster, actor, false, cancellationToken).ConfigureAwait(false);
            case "exec":
                return await ExecuteAsync(command, actor, pipe, cancellationToken).ConfigureAwait(false);
        }
        TerminalTarget target = peers.Select(command).Targets.Single();
        if (target.Reason is not null)
        {
            return Error(2, target.Reason + ": check --cluster and --peer with terminal targets.");
        }
        switch (command.Action)
        {
            case "shells":
                TerminalShell[] shells = await peers.SendAsync<TerminalShell[]>(target, "terminal.shells", new { }, true, cancellationToken).ConfigureAwait(false);
                string? userPath = shells.FirstOrDefault(item => TerminalShell.IsUserAlias(item.Path))?.Path;
                if (userPath is not null || shells.Any(item => TerminalShell.IsStorePackage(item.Path)))
                {
                    string hint = "Check the user's PowerShell app execution alias on the target PC, or install standard PowerShell 7.";
                    if (userPath is not null)
                    {
                        hint = "Use the app execution alias with --shell for user sessions only, not the versioned package path.";
                    }
                    return TerminalReply.Create(0, new { target, shells, storePowerShell = new { userPath, hint } });
                }
                return TerminalReply.Create(0, new { target, shells });
            case "capabilities":
                return await CapabilitiesAsync(target, cancellationToken).ConfigureAwait(false);
            case "open":
                target = await peers.AuthorizeAsync(target, command.Privilege, true, cancellationToken).ConfigureAwait(false);
                TerminalView opened = await sharing.OpenAsync(target, command.Shell, cancellationToken).ConfigureAwait(false);
                Record(command with { SessionId = opened.SessionId }, actor, 0);
                await sharing.RelayAsync(pipe, target, opened.SessionId, opened.Owner, null, opened.Shell, actor, cancellationToken).ConfigureAwait(false);
                return null;
            case "attach":
            case "detach":
            case "close":
                (TerminalReply? result, TerminalView? view) = await sharing.ControlAsync(target, command, actor, cancellationToken).ConfigureAwait(false);
                if (view is not null)
                {
                    Record(command, actor, 0);
                    await sharing.RelayAsync(pipe, target, view.SessionId, view.Owner, null, view.Shell, actor, cancellationToken).ConfigureAwait(false);
                }
                return result;
            default: return Error(2, "Unknown action. Use terminal --help.");
        }
    }

    /// <summary>旧版で直接起動の契約を確認できなければ、シェルの情報だけを示します。</summary>
    /// <returns>接続先の権限ごとの実行ユーザーと利用可否です。</returns>
    private async Task<TerminalReply> CapabilitiesAsync(TerminalTarget target, CancellationToken cancellationToken = default)
    {
        TerminalCapabilities modes = await peers.SendAsync<TerminalCapabilities>(target, "terminal.capabilities", new { }, true, cancellationToken).ConfigureAwait(false);
        try
        {
            TerminalAccess access = await peers.SendAsync<TerminalAccess>(target, "terminal.access", new { }, true, cancellationToken).ConfigureAwait(false);
            string? ptyReason = access.Pty ? null
                                           : "terminal.ptyUnavailable";
            return TerminalReply.Create(0, new { target, access.User, access.Administrator, access.Pty, ptyReason, access.Direct, access.UserReason, access.AdministratorReason, modes });
        }
        catch (IOException)
        {
            return TerminalReply.Create(5, new { target, modes, direct = false, reason = "terminal.accessUnconfirmed" });
        }
    }

    /// <summary>新規起動で発行されたチケットを CLI に渡さず、ここで一度だけ使用します。</summary>
    /// <returns>新しい接続がない場合は操作の状態です。</returns>
    private async Task<TerminalReply?> ExecuteAsync(TerminalCommand command, string actor, Stream pipe, CancellationToken cancellationToken = default)
    {
        (TerminalReply reply, TerminalStarted? started, TerminalTarget? target) = await batches.ExecuteAsync(command, actor, cancellationToken).ConfigureAwait(false);
        if (started?.Owner is Guid owner && started.Result.SessionId is Guid session)
        {
            Record(command with { SessionId = session }, actor, reply.Code, reply.Data);
            await sharing.RelayAsync(pipe, target!, session, owner, command.OperationId, command.Application!.Executable, actor, cancellationToken).ConfigureAwait(false);
            return null;
        }
        if (started?.Input is TerminalTicket ticket)
        {
            using TcpClient client = await peers.ConnectAsync(target!, ticket, cancellationToken).ConfigureAwait(false);
            using NetworkStream network = client.GetStream();
            Record(command, actor, reply.Code, reply.Data);
            await TerminalPackets.WriteAsync(pipe, reply with { Stream = "stdin" }, TerminalPackets.ResponseLimit, cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[] chunk = await TerminalPackets.ReadAsync<byte[]>(pipe, 16384, cancellationToken).ConfigureAwait(false);
                await TerminalPackets.WriteAsync(network, chunk, 16384, cancellationToken).ConfigureAwait(false);
                if (chunk.Length == 0)
                {
                    break;
                }
            }
            return null;
        }
        return reply;
    }

    /// <summary>パイプの同一ユーザー制限で照合したアカウントを使い、表示名の自己申告には依存しません。</summary>
    /// <returns>操作履歴の所有者です。</returns>
    private static string Operator()
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User!.Value;
        }
        return Environment.UserName;
    }

    /// <summary>一括実行では、指定した条件ではなく確定した対象と元の操作 ID を記録します。</summary>
    private void Record(TerminalCommand command, string actor, int code, JsonElement data = default)
    {
        JsonElement items = Field(data, "results");
        if (items.ValueKind != JsonValueKind.Array)
        {
            items = Field(data, "targets");
        }
        IEnumerable<object> targets = [];
        if (items.ValueKind == JsonValueKind.Array)
        {
            // 応答全体には引数や出力が含まれるため、照合に使う項目だけを抜き出します。
            targets = items.EnumerateArray().Select(item => new
            {
                peer = Text(item, "peerId"),
                host = Text(item, "hostId"),
                instance = Text(item, "instanceId"),
                requestId = Text(item, "requestId"),
                privilege = Text(Field(item, "principal"), "privilege"),
                outcome = Text(item, "outcome"),
            });
        }
        string? privilege = Text(Field(data, "principal"), "privilege");
        bool explicitMode = command.Action is "open" or "attach" or "exec" or "preview" or "close";
        if (explicitMode)
        {
            privilege = command.Privilege;
        }
        var entry = new
        {
            at = DateTimeOffset.UtcNow,
            actor,
            command.Cluster,
            command.Peers,
            command.Action,
            privilege,
            targets,
            command.SessionId,
            planId = Text(data, "planId") ?? command.PlanId?.ToString("D"),
            operationId = Text(data, "operationId") ?? command.OperationId?.ToString("D"),
            code,
        };

        using (audit.EnterScope())
        {
            string path = Path.Combine(TerminalFiles.Root(options.StateDirectory), "commands.log");
            if (File.Exists(path) && 4 * 1024 * 1024 <= new FileInfo(path).Length)
            {
                File.Move(path, path + ".1", true);
            }
            File.AppendAllText(path, JsonSerializer.Serialize(entry, ContractJson.Options) + Environment.NewLine);
        }
    }

    /// <summary>応答の種類によって存在しない項目は補いません。</summary>
    /// <returns>指定した項目だけを返します。</returns>
    private static JsonElement Field(JsonElement data, string name)
        => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out JsonElement value) ? value
                                                                                                      : default;

    /// <summary>監査に含める識別子を取り出します。</summary>
    /// <returns>文字列以外は記録しません。</returns>
    private static string? Text(JsonElement data, string name)
    {
        JsonElement value = Field(data, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString()
                                                       : null;
    }

    /// <summary>診断用の本文と終了コードをそろえます。</summary>
    /// <returns>入力や出力を含まない理由です。</returns>
    private static TerminalReply Error(int code, string reason) => TerminalReply.Create(code, new { exitCode = code, reason }, reason);
}
