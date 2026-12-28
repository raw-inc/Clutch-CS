using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

/// <summary>受信処理が一つのソケットを読み終えてから、同じポートの次の世代に切り替えます。</summary>
internal sealed class DatagramReceiver : IDisposable
{
    private readonly int port;
    private readonly TimeProvider clock;
    private readonly Func<int, UdpClient> open;
    private readonly Func<string, CancellationToken, ValueTask<NetworkProfile?>>? observe;
    private UdpClient socket;

    /// <summary>ポート競合は従来どおり起動時に検出します。ループバックには Windows の分類がありません。</summary>
    internal DatagramReceiver(int port, IPAddress address, TimeProvider clock,
        Func<string, CancellationToken, ValueTask<NetworkProfile?>>? observe = null, Func<int, UdpClient>? open = null)
    {
        this.clock = clock;
        this.port = port;
        this.open = open ?? Bind;
        this.observe = observe;
        if (OperatingSystem.IsWindows() && !IPAddress.IsLoopback(address))
        {
            this.observe ??= WindowsNetworkProfiles.ReadAsync;
        }
        socket = this.open(port);
    }

    /// <summary>パケットが届かない間も、選択した NIC の接続先と分類を定期的に確認します。</summary>
    /// <returns>最後の受信処理の終了です。</returns>
    internal async Task RunAsync(string interfaceId, Func<UdpClient, CancellationToken, Task> receive, CancellationToken cancellationToken = default)
    {
        if (observe is null)
        {
            await receive(socket, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Windows 起動時に Public で開いた待受は、Private に切り替わっても WFP に遮断され続ける場合があります。
        // IP が同じだとアドレス変更通知は頼れません。最初の bind と監視開始の間に切り替わる場合も
        // あるため、分類を初めて取得したときも、その分類の下で待受を作り直します。
        // https://github.com/raw-inc/Clutch-CS/issues/314#issuecomment-8111578056
        NetworkProfile? active = null;
        bool reported = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            using CancellationTokenSource generation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using Task reading = receive(socket, generation.Token);
            NetworkProfile? next = null;
            try
            {
                while (!reading.IsCompleted)
                {
                    if (ReferenceEquals(await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(1), clock, generation.Token)).ConfigureAwait(false), reading))
                    {
                        return;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        next = await observe(interfaceId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException && (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
                    {
                        // NLM の HRESULT は COMException 以外の例外にも変換されます。
                        // 分類の取得だけが失敗した場合は、使用中の待受を止めずに次の確認を待ちます。
                        if (!reported)
                        {
                            Trace.TraceWarning("UDP profile query failed: {0}, {1}", interfaceId, error.HResult);
                            reported = true;
                        }
                        continue;
                    }
                    if (next is null)
                    {
                        active = null;
                    }
                    else if (next != active)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                // ソケット交換で取り消すのは受信待ちだけです。受け付けた要求は引き続き処理し、元の相手へ応答します。
                await generation.CancelAsync().ConfigureAwait(false);
                await reading.ConfigureAwait(false);
            }
            if (next is null || next == active || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                // 新しい bind が失敗しても元のソケットで受信を再開し、次の観測で再試行します。
                using UdpClient previous = Interlocked.Exchange(ref socket, open(port));
                active = next;
                reported = false;
            }
            catch (SocketException error)
            {
                if (!reported)
                {
                    Trace.TraceWarning("UDP rebind failed: {0}:{1}, {2}", interfaceId, port, error.SocketErrorCode);
                    reported = true;
                }
            }
        }
    }

    /// <summary>UDP 受信バッファと到着 NIC の判定を初回と再作成で揃えます。</summary>
    /// <returns>指定ポートで待受を始めたソケットです。</returns>
    // 抑制理由: 成功時は受信ループが所有し、設定または bind に失敗した場合だけここで破棄します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW141", Justification = "成功時は呼び出し元に所有権を移します。"),
     System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW140", Justification = "待受を開始できなかった場合だけ解放します。")]
    internal static UdpClient Bind(int port)
    {
        UdpClient receiver = new(AddressFamily.InterNetwork);
        bool bound = false;
        try
        {
            // 断片や応答が続けて届いても、OS の既定キューが小さい環境で欠落しにくくします。
            receiver.Client.ReceiveBufferSize = 1024 * 1024;
            receiver.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            receiver.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            receiver.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            bound = true;
            return receiver;
        }
        finally
        {
            if (!bound)
            {
                receiver.Dispose();
            }
        }
    }

    /// <summary>最後の世代のソケットを解放します。</summary>
    public void Dispose() => socket.Dispose();
}
