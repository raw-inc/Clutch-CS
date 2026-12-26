using System.Text.Json.Nodes;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Fields;

/// <summary>スクリプトノードと CustomNode で明示型の候補と JSON 形式を揃えます。</summary>
internal static class ScriptTypeChoices
{
    private static readonly string[] typeNames = ["any", "boolean", "byte", "integer", "int64", "number", "decimal", "char", "string", "path", "array", "object"];

    internal static IReadOnlyList<string> Names => typeNames;

    /// <summary>指定した項目だけを変更し、他の引数や構造化された型の指定を維持します。</summary>
    /// <returns>編集後の型指定です。</returns>
    internal static JsonObject Choose(JsonNode? original, string? argument, string? type)
    {
        JsonObject manual = original?.DeepClone() as JsonObject ?? new();
        JsonObject arguments = manual["arguments"] as JsonObject ?? new();
        JsonNode? selected = null;
        if (!string.IsNullOrEmpty(type))
        {
            selected = new JsonObject { ["type"] = type };
        }
        if (argument is null)
        {
            manual["result"] = selected;
        }
        else
        {
            arguments[argument] = selected;
        }
        if (arguments.Parent is null)
        {
            manual["arguments"] = arguments;
        }
        return manual;
    }

    /// <summary>構造が未確定な入力は選択済みの型として扱いません。</summary>
    /// <returns>明示した型名または空文字です。</returns>
    internal static string Read(JsonNode? original, string? argument)
    {
        JsonObject? manual = original as JsonObject;
        JsonNode? selected = argument is null ? manual?["result"]
                                              : (manual?["arguments"] as JsonObject)?[argument];
        JsonValue? value = (selected as JsonObject)?["type"] as JsonValue;
        if (value is not null && value.TryGetValue(out string? type))
        {
            return type ?? string.Empty;
        }
        return string.Empty;
    }
}
