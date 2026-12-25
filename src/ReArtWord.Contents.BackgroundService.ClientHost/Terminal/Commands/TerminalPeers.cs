using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.ClientHost.Networking;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transfers;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Observers;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>検出した経路を一つに絞り、同名の別実体や別の NIC への振替を防ぎます。</summary>
internal sealed class TerminalPeers(ObserverConnection connection)
{
    /// <summary>除外前の件数と、各ピアへの到達可否を保持します。</summary>
    /// <returns>検出数と対象一覧です。</returns>
    internal (int Detected, TerminalTarget[] Targets) Select(TerminalCommand command)
    {
        IReadOnlyList<PeerInfo> peers = Members(command.Cluster);
        string[] known = peers.Select(peer => peer.PeerId).Distinct(StringComparer.Ordinal).ToArray();
        if (command.Exclude.Except(known, StringComparer.Ordinal).Any())
        {
            throw new ArgumentException("Unknown --exclude-peer. Check terminal targets before excluding peers.");
        }
        IEnumerable<string> requested = command.All ? known.Except(command.Exclude, StringComparer.Ordinal)
                                                    : command.Peers;
        TerminalTarget[] targets = requested.Select(peer => Resolve(command.Cluster, peer)).ToArray();
        if (targets.Length == 0 || command.ExpectCount is int expected && expected != targets.Length)
        {
            throw new ArgumentException("Empty target set or --expect-count mismatch. Check terminal targets.");
        }
        return (known.Length, targets);
    }

    /// <summary>照会不能な対象も明示します。識別子の大文字小文字は区別します。</summary>
    /// <returns>実行の直前にも確認する経路と識別子です。</returns>
    internal TerminalTarget Resolve(string cluster, string name)
    {
        PeerInfo[] matches = Members(cluster).Where(peer => string.Equals(peer.PeerId, name, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
        {
            string reason = matches.Length == 0 ? "peer.notDiscovered"
                                                : "peer.ambiguous";
            return new(cluster, name, "", Guid.Empty, null, default, "unavailable", reason, null);
        }
        PeerInfo peer = matches[0];
        ClientNetworkBinding? binding = connection.FindObserver(cluster, name)?.CaptureBindingStatus().Binding;
        string? route = null, problem = null;
        if (binding is null)
        {
            problem = "peer.routeUnavailableOrAmbiguous";
        }
        else
        {
            route = FormattableString.Invariant($"{binding.InterfaceId}/{binding.BindAddress}:{binding.Port}/{binding.BroadcastAddress} -> {peer.Address}:{peer.Port}");
        }
        return new(cluster, name, peer.HostId, peer.InstanceId, route, peer.LastSeen, peer.Status.ToString(), problem, null);
    }

    /// <summary>管理要求を送る直前に、選択した経路と実体を再照合します。</summary>
    /// <returns>固定したピアからの応答です。</returns>
    internal async Task<T> SendAsync<T>(TerminalTarget target, string operation, object body, bool readOnly, CancellationToken cancellationToken = default)
    {
        UdpObserver observer = Observer(target);
        PeerManagementClient remote = new((_, _) => observer);
        FileTransferPeer address = new(target.ClusterId, target.PeerId, target.InstanceId);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        if (body is TerminalLaunch launch)
        {
            return await remote.SendAsync<T>(address, operation, body, false, launch.Key.RequestId, limit.Token).ConfigureAwait(false);
        }
        return await remote.SendAsync<T>(address, operation, body, readOnly, limit.Token).ConfigureAwait(false);
    }

    /// <summary>起動に使う権限を固定します。未対応の Core に直接起動を送りません。</summary>
    /// <returns>選択した実行ユーザーを加えた対象です。</returns>
    internal async Task<TerminalTarget> AuthorizeAsync(TerminalTarget target, string privilege, bool pty, CancellationToken cancellationToken = default)
    {
        if (target.Reason is not null)
        {
            throw new ArgumentException(target.Reason + ": check --cluster and --peer with terminal targets.");
        }
        TerminalAccess access = await SendAsync<TerminalAccess>(target, "terminal.access", new { }, true, cancellationToken).ConfigureAwait(false);
        if (pty && !access.Pty || !access.Direct)
        {
            throw new InvalidOperationException("terminal.unsupported");
        }
        TerminalPrincipal user = access.Select(privilege) ?? throw new UnauthorizedAccessException();
        if (target.Principal is not null && target.Principal != user)
        {
            throw new UnauthorizedAccessException();
        }
        return target with { Principal = user };
    }

    /// <summary>チケットは発行元のタイマーが失効させます。接続元の時計で拒否はしません。</summary>
    /// <returns>固定した NIC から接続し、一度だけ認証した TCP 接続です。</returns>
    // 抑制理由: 接続成功時だけ所有権を中継へ渡します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW141", Justification = "成功時だけ中継元に所有権を渡し、失敗時は finally で解放します。")]
    internal async Task<TcpClient> ConnectAsync(TerminalTarget target, TerminalTicket ticket, CancellationToken cancellationToken = default)
    {
        UdpObserver observer = Observer(target);
        PeerInfo peer = Members(target.ClusterId).Single(value => value.InstanceId == target.InstanceId);
        ClientNetworkBinding binding = observer.CaptureBindingStatus().Binding;
        if (ticket.Port < 1 || 65535 < ticket.Port || ticket.Token.Length != 64)
        {
            throw new InvalidDataException("Invalid terminal ticket.");
        }
        TcpClient? client = new(new IPEndPoint(IPAddress.Parse(binding.BindAddress), 0)) { NoDelay = true };
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(IPAddress.Parse(peer.Address), ticket.Port, timeout.Token).ConfigureAwait(false);
            await client.GetStream().WriteAsync(Convert.FromHexString(ticket.Token), timeout.Token).ConfigureAwait(false);
            TcpClient result = client;
            client = null;
            return result;
        }
        finally
        {
            using TcpClient? unused = client;
        }
    }

    /// <summary>一覧の再取得で変化する観測時刻は、経路の同一性には含めません。</summary>
    /// <returns>対象を一意に観測している経路です。</returns>
    private UdpObserver Observer(TerminalTarget target)
    {
        UdpObserver observer = connection.FindObserver(target.ClusterId, target.PeerId) ?? throw new IOException("peer.routeUnavailable");
        TerminalTarget current = Resolve(target.ClusterId, target.PeerId);
        if (current.Reason is not null || target.InstanceId != current.InstanceId || !string.Equals(target.HostId, current.HostId, StringComparison.Ordinal)
            || !string.Equals(target.Route, current.Route, StringComparison.Ordinal))
        {
            throw new IOException("peer.changed");
        }
        return observer;
    }

    /// <summary>指定したクラスターだけを選択します。</summary>
    /// <returns>現在の検出一覧です。</returns>
    private IReadOnlyList<PeerInfo> Members(string cluster)
        => connection.GetClusters().SingleOrDefault(item => string.Equals(item.ClusterId, cluster, StringComparison.Ordinal))?.Peers ?? [];

    /// <summary>他のピアの処理へ波及させない局所的な照会失敗を判定します。</summary>
    /// <returns>応答を確認できない場合は true。</returns>
    internal static bool Unconfirmed(Exception error)
        => error is IOException or InvalidDataException or SocketException or JsonException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException;
}
