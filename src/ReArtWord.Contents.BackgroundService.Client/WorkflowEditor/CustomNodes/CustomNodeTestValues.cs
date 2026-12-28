using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Values;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>単発実行と保存済みのテストで、文字列・JSON・バイナリを同じ入力規則で扱います。</summary>
internal static class CustomNodeTestValues
{
    /// <summary>省略可能な引数の空欄は、関数側の既定値を使うため送信しません。</summary>
    /// <returns>配置時の接続制限とは独立したテスト入力です。</returns>
    internal static Dictionary<string, NodeValue> Arguments(ScriptContract contract, IReadOnlyDictionary<string, string> inputs)
    {
        Dictionary<string, NodeValue> values = new(StringComparer.Ordinal);
        foreach ((string name, ValueTypeDefinition type) in contract.Arguments)
        {
            string raw = inputs.GetValueOrDefault(name) ?? string.Empty;
            if (raw.Length != 0 || !type.Optional)
            {
                values.Add(ScriptInputPorts.Name(name), Parse(type, raw));
            }
        }
        return values;
    }

    /// <summary>表示用の短縮や文字列化より先に、期待値を実際の型で読み取ります。</summary>
    /// <returns>引数または期待する戻り値です。</returns>
    internal static NodeValue Parse(ValueTypeDefinition type, string raw) => type.Type switch
    {
        "binary" => NodeValue.FromBytes(Convert.FromBase64String(raw)),
        "string" or "char" or "path" => NodeValue.FromObject(raw),
        _ => NodeValue.FromJson(JsonSerializer.Deserialize<JsonElement>(raw)),
    };

    /// <summary>配列の順序は維持し、JSON オブジェクトのプロパティ順や数値の表記差は無視します。</summary>
    /// <returns>表示上は同じ長さでも、異なるバイト列は一致しません。</returns>
    internal static bool Equal(NodeValue actual, NodeValue expected)
    {
        if (actual.Kind != expected.Kind)
        {
            return false;
        }
        return actual.Kind == EValueKind.Binary ? actual.Binary.Span.SequenceEqual(expected.Binary.Span)
                                                : JsonElement.DeepEquals(actual.Json, expected.Json);
    }

    /// <summary>テストの実測値は、単発実行の表示上限で省略せず保存します。</summary>
    /// <returns>そのまま期待値欄で使える表現です。</returns>
    private static string Format(NodeValue value)
    {
        if (value.Kind == EValueKind.Binary)
        {
            return Convert.ToBase64String(value.Binary.Span);
        }
        return JsonSerializer.Serialize(value.Json, ContractJson.Options);
    }

    /// <summary>例外を期待していても、起動失敗や通信切断、停止操作で成功したことにはしません。</summary>
    /// <returns>確定した戻り値か利用者コードの例外だけを照合し、その他は判定不能とします。</returns>
    internal static CustomNodeTestResult Compare(CustomNodeTestCase item, NodeValue? expected, ScriptTrialState state, string source, string peer)
    {
        NodeResult result = state.Result ?? throw new InvalidOperationException();
        string output = "value", failed = "script.executionFailed";
        string actual = result.Message ?? result.ReasonCode ?? result.Route;
        bool? matched = null;
        if (result.Outcome == EOutcome.Succeeded && result.Outputs.TryGetValue(output, out NodeValue? value))
        {
            actual = Format(value);
            matched = !item.Throws && expected is not null && Equal(value, expected);
        }
        else if (result.Outcome == EOutcome.Failed && string.Equals(result.ReasonCode, failed, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(state.ExceptionType))
        {
            string type = item.ExceptionType.Trim();
            string name = state.ExceptionType;
            matched = item.Throws && (type.Length == 0 || string.Equals(type, name, StringComparison.Ordinal)
                || string.Equals(type, name[(name.LastIndexOf('.', StringComparison.Ordinal) + 1)..], StringComparison.Ordinal));
            actual = result.Message ?? name;
        }
        return new(source, item.Fingerprint(), peer, DateTimeOffset.UtcNow, actual, matched);
    }
}
