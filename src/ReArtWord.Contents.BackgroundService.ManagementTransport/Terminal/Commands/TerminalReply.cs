using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>ローカル端末に返す結果と、同じ接続で続ける入出力の種類です。</summary>
/// <param name="Code">CLI の終了コード。</param>
/// <param name="Data">標準出力に表示する情報。</param>
/// <param name="Message">標準エラー出力に表示する案内。</param>
/// <param name="Stream">pty または stdin。</param>
/// <param name="Confirmation">利用者に確認した対象の照合値。</param>
public sealed record TerminalReply(int Code, JsonElement Data, string? Message = null, string? Stream = null, string? Confirmation = null)
{
    /// <summary>共有契約の項目名で出力を作成します。</summary>
    /// <returns>CLI に返す応答です。</returns>
    public static TerminalReply Create(int code, object value, string? message = null, string? stream = null, string? confirmation = null)
        => new(code, JsonSerializer.SerializeToElement(value, ContractJson.Options), message, stream, confirmation);
}
