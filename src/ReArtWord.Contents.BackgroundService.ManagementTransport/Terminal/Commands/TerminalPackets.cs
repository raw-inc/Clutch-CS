using System.Buffers.Binary;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>ローカルの制御要求と端末フレームを長さ付きで読み書きします。</summary>
public static class TerminalPackets
{
    /// <summary>制御要求の上限は ClientHost の HTTP 要求と同じにします。</summary>
    public static int RequestLimit => 4 * 1024 * 1024;

    /// <summary>管理 CLI が読み取る応答の上限です。</summary>
    public static int ResponseLimit => 16 * 1024 * 1024;

    /// <summary>長さを確認してから本文を読みます。</summary>
    /// <returns>受信した要求または結果です。</returns>
    public static async Task<T> ReadAsync<T>(Stream stream, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size < 1 || limit < size)
        {
            throw new InvalidDataException("Invalid terminal packet size.");
        }
        byte[] data = new byte[size];
        await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data, ContractJson.Options) ?? throw new InvalidDataException("Missing terminal packet.");
    }

    /// <summary>本文をすべて組み立ててから長さと一緒に送ります。</summary>
    /// <returns>一件の送信完了です。</returns>
    public static async Task WriteAsync<T>(Stream stream, T value, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, ContractJson.Options);
        if (limit < bytes.Length)
        {
            throw new InvalidDataException("Terminal packet is too large.");
        }
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
