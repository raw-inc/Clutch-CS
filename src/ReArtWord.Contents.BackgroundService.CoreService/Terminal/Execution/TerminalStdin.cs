using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.CoreService.Terminal.Execution;

/// <summary>接続許可を一度だけ検証し、パイプの入力を転送します。再接続や再送はしません。</summary>
internal sealed class TerminalStdin : IDisposable
{
    private readonly TcpListener listener;
    private readonly byte[] token = RandomNumberGenerator.GetBytes(32);

    /// <summary>既存の端末接続と同じ NIC と受付期限を使います。</summary>
    internal TerminalStdin(string address)
    {
        listener = new(IPAddress.Parse(address), 0);
        listener.Start(1);
        Ticket = new(((IPEndPoint)listener.LocalEndpoint).Port, Convert.ToHexString(token), DateTimeOffset.UtcNow.AddSeconds(15));
    }

    /// <summary>開始要求にだけ返す接続許可です。</summary>
    internal TerminalTicket Ticket
    {
        get;
    }

    /// <summary>空フレームは明示的な EOF です。切断を正常な EOF として報告しません。</summary>
    /// <returns>入力を最後まで書き込めたかどうかです。</returns>
    internal async Task<bool> PumpAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        try
        {
            using CancellationTokenSource admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            admission.CancelAfter(TimeSpan.FromSeconds(15));
            using TcpClient client = await listener.AcceptTcpClientAsync(admission.Token).ConfigureAwait(false);
            listener.Stop();
            using NetworkStream stream = client.GetStream();
            byte[] received = new byte[token.Length];
            await stream.ReadExactlyAsync(received, admission.Token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(received, token))
            {
                return false;
            }
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[] data = await TerminalPackets.ReadAsync<byte[]>(stream, 16384, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                {
                    return true;
                }
                await destination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            return false;
        }
        catch (Exception exception) when (exception is SocketException or IOException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            destination.Close();
        }
    }

    /// <summary>受付を停止し、認証用の値を消去します。</summary>
    public void Dispose()
    {
        listener.Dispose();
        CryptographicOperations.ZeroMemory(token);
    }
}
