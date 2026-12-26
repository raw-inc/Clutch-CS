using System.Text.Json;
using System.Text.Json.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;

namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>通常のワークフローと同じ保存・反映単位で共有するコード定義です。テスト入力や停止位置は共有しません。</summary>
/// <param name="Source">言語、入口、補助ファイルと明示型です。</param>
/// <param name="Category">ノードの分類名です。</param>
/// <param name="ConnectionOnly">配置時に定数を受け取らない引数です。</param>
/// <param name="Analysis">このファイル集合を検査した結果です。</param>
public sealed record CustomNodeProject(ScriptAnalysisRequest Source, string Category, IReadOnlyList<string> ConnectionOnly, ScriptAnalysis? Analysis = null)
{
    /// <summary>定義文書専用の種類です。実行ノードとしては登録しません。</summary>
    public static string DefinitionType => "custom.definition";

    /// <summary>配置時にはソースを複製せず、定義 ID だけを保存します。</summary>
    public static string CallPrefix => "custom.call:";

    /// <summary>配置ノードの種類を生成します。</summary>
    /// <returns>定義を参照する識別子です。</returns>
    public static string CallType(string id) => CallPrefix + Uri.EscapeDataString(id);

    /// <summary>通常のサブワークフローとコード定義の配置を区別します。</summary>
    /// <returns>コード定義の参照なら true です。</returns>
    public static bool IsCall(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.StartsWith(CallPrefix, StringComparison.Ordinal);
    }

    /// <summary>保存用の文書からコード定義を読み出します。</summary>
    /// <returns>設定の解析結果です。</returns>
    public static CustomNodeProject Read(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.IsCustomNode || definition.Nodes[0].Settings.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("custom.definition");
        }
        return definition.Nodes[0].Settings.Deserialize<CustomNodeProject>(ContractJson.Options) ?? throw new FormatException("custom.definition");
    }

    /// <summary>共同編集と版比較では、コードと端子の契約を一つのノードとして扱います。</summary>
    /// <returns>実行対象にならない定義だけの文書です。</returns>
    public WorkflowDefinition Document(string id, string name)
        => new WorkflowDefinition(id, name, [new("definition", DefinitionType, JsonSerializer.SerializeToElement(this, ContractJson.Options))], []) { IsRecipe = true };

    /// <summary>検査済みのプロジェクトから通常のスクリプトノードに渡す設定を作成します。</summary>
    /// <returns>呼び出し側の実行先、入力、重複実行方針を引き継いだノードです。</returns>
    public NodeDefinition Bind(NodeDefinition placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (Source is null || Source.Files is null || !ScriptFiles.Valid(Source) || string.IsNullOrWhiteSpace(Category) || 64 < Category.Length
            || ConnectionOnly is null || Analysis?.Contract?.Result is null || Analysis.Contract.Arguments is not { } arguments || Analysis.Diagnostics is not { Count: 0 }
            || ConnectionOnly.Any(name => string.IsNullOrWhiteSpace(name) || !arguments.ContainsKey(name)))
        {
            throw new FormatException("custom.invalid");
        }
        JsonObject settings = JsonSerializer.SerializeToNode(Source, ContractJson.Options)!.AsObject();
        settings.Remove("language");
        settings.Remove("continuous");
        settings.Remove("syntaxOnly");
        if (Source.PythonPath is null)
        {
            settings.Remove("pythonPath");
        }
        if (Source.NodePath is null)
        {
            settings.Remove("nodePath");
        }
        settings["inputMode"] = "individual";
        settings["analysis"] = JsonSerializer.SerializeToNode(Analysis, ContractJson.Options);
        NodeDefinition script = placement with { Type = "script." + Source.Language, Settings = JsonSerializer.SerializeToElement(settings) };
        if (ScriptSettings.Confirmed(script.Type, script.Settings) is null)
        {
            throw new FormatException("custom.staleAnalysis");
        }
        return script;
    }

    /// <summary>配置する前から、実行に使うスクリプトと同じ型と必須性を表示します。</summary>
    /// <returns>コードや依存パッケージを含まない公開端子の宣言です。</returns>
    public NodeDescriptor Describe(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        NodeDefinition script = Bind(definition.Nodes[0]);
        string language = Source.Language switch { "csharp" => "C#", "python" => "Python", "javascript" => "JavaScript", _ => Source.Language };
        NodeDescriptor descriptor = new(CallType(definition.Id), definition.Name, Category.Trim(), "CustomNode · " + language,
            ENodeKind.Action, EExecutionLocation.ExplicitPeer, [], [new("value") { DataType = Analysis!.Contract!.Result }], ["success"],
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}"""))
        { HasAsyncCompletion = true };
        NodeDescriptor typed = ScriptInputPorts.Resolve(descriptor, script);
        return typed with
        {
            Inputs = typed.Inputs.Select(port => port with { ConnectionOnly = ConnectionOnly.Contains(ScriptInputPorts.Argument(port.Name)!, StringComparer.Ordinal) }).ToArray(),
        };
    }
}
