using System.Text.Json;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.CommandLine;

/// <summary>終了コードの判定には、契約で定義された一つの状態名だけを使います。</summary>
/// <typeparam name="T">予約の状態または操作の結果です。</typeparam>
internal sealed class CliStatusConverter<T> : JsonConverter<T> where T : struct, Enum
{
    // .NET 11 の JsonStringEnumConverter は Flags のない列挙型でもカンマ区切りの名前を合成します。
    // 予約の "starting,running" が 1 | 2 = 3 (Completed) になるため、数値入力の禁止だけでは誤判定を防げません。
    private static readonly Dictionary<string, T> names = Enum.GetValues<T>().ToDictionary(
        value => JsonSerializer.SerializeToElement(value, ContractJson.Options).GetString()!, StringComparer.Ordinal);

    /// <summary>型付きの応答と、段階別に返された結果の両方で同じ名前を受け付けます。</summary>
    /// <returns>契約にない名前なら null。</returns>
    internal static T? FromName(string name)
        => names.TryGetValue(name, out T value) ? value
                                                : null;

    /// <summary>数値や複数の名前は未確認の応答として扱います。</summary>
    /// <returns>受信した名前に対応する値です。</returns>
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || FromName(reader.GetString()!) is not T value)
        {
            throw new JsonException("状態を特定できません。");
        }
        return value;
    }

    /// <summary>書き出す場合は管理 API と同じ名前を使います。</summary>
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, ContractJson.Options);
}
