using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

/// <summary>退役済み ID の再確認を促す通知です。旧版の参加通知や本体の共有版は変更しません。</summary>
public static class RetirementNotice
{
    /// <summary>旧版でも未知の一時通知として読み飛ばせる種類です。</summary>
    public static string Kind => "membership.retired";

    /// <summary>管理ポートと発見専用ポートに同じ対象を通知します。</summary>
    /// <returns>送信完了です。通知だけで退役を確定することはありません。</returns>
    public static async Task SendAsync(UdpTransport transport, WireMessage hello, int port, IReadOnlyList<string> retired, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(hello);
        ArgumentNullException.ThrowIfNull(retired);
        JsonElement body = JsonSerializer.SerializeToElement(new { Kind, Value = NodeValue.FromObject(retired) }, ContractJson.Options);
        WireMessage notice = hello with { Kind = "transient", Id = Guid.NewGuid(), Body = body };
        await transport.SendAsync(notice, cancellationToken).ConfigureAwait(false);
        if (port != DiscoveryProtocol.Port)
        {
            await transport.SendToPortAsync(notice with { Id = Guid.NewGuid() }, DiscoveryProtocol.Port, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>発見専用の受信側では、通常の一時通知を展開しません。</summary>
    /// <returns>発見一覧から除く同一クラスタの Peer ID です。</returns>
    internal static string[]? Read(WireMessage message)
    {
        string transient = "transient", kind = "kind", value = "value";
        if (!string.Equals(message.Kind, transient, StringComparison.Ordinal) || message.Body.ValueKind != JsonValueKind.Object
            || !message.Body.TryGetProperty(kind, out JsonElement type) || type.ValueKind != JsonValueKind.String
            || !string.Equals(type.GetString(), Kind, StringComparison.Ordinal) || !message.Body.TryGetProperty(value, out JsonElement payload))
        {
            return null;
        }
        return payload.Deserialize<NodeValue>(ContractJson.Options)?.Json.Deserialize<string[]>();
    }
}
