using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Binding;

namespace ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

/// <summary>定義タブでは契約だけを検証し、配置先をコンパイルするときに初めて実行ノードを作ります。</summary>
internal static class CustomNodeCompiler
{
    /// <summary>外部入力がない段階でも、実行に必要なコードと解析結果の対応を検査します。</summary>
    /// <returns>待受や実行入口を持たない保存用の定義です。</returns>
    internal static CompilationResult Compile(WorkflowDefinition definition, NodeRegistry registry)
    {
        NodeDefinition entry = definition.Nodes[0];
        if (!definition.IsRecipe || definition.IsDashboard || definition.Enabled || definition.Wires is not { Count: 0 }
            || string.IsNullOrWhiteSpace(definition.Id) || string.IsNullOrWhiteSpace(definition.Name) || string.IsNullOrWhiteSpace(entry.Id)
            || entry.Inputs is not null || entry.Target is not null || entry.StartOnLoad || entry.Safety is not null)
        {
            return new(null, [new("custom.structure", "CustomNode の定義には配線や実行先を指定できません。")]);
        }
        try
        {
            NodeDefinition script = CustomNodeProject.Read(definition).Bind(entry);
            IReadOnlyList<ValidationIssue> issues = registry.Find(script.Type)?.Validate(script) ?? [new("custom.language", "この言語は利用できません。")];
            if (issues.Count != 0)
            {
                return new(null, issues);
            }
            return new(new(ContractJson.Copy(definition), ContractJson.Hash(definition), [], new Dictionary<string, IReadOnlyList<WireDefinition>>(StringComparer.Ordinal)), []);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or InvalidOperationException)
        {
            return new(null, [new("custom.invalid", "ファイル構成と入力方法を確認し、コードを再解析してください。", entry.Id)]);
        }
    }

    /// <summary>配置側の入力だけを受け継ぎ、コードやパッケージを設定端子から差し替えさせません。</summary>
    /// <returns>ワークフローの実行計画に固定するスクリプトです。</returns>
    internal static NodeDefinition Expand(WorkflowDefinition parent, NodeDefinition call, NodeDefinition copy, WorkflowDefinition definition)
    {
        CustomNodeProject project = CustomNodeProject.Read(definition);
        if (!definition.IsRecipe || !CustomNodeProject.IsCall(call.Type) || call.Settings.ValueKind != JsonValueKind.Object
            || call.Settings.GetPropertyCount() != 0 || call.Inputs?.Keys.Any(SettingsBinding.IsPort) == true
            || parent.Wires.Any(wire => string.Equals(wire.ToNode, call.Id, StringComparison.Ordinal) && SettingsBinding.IsPort(wire.ToPort)))
        {
            throw new FormatException("custom.placement");
        }
        NodeDefinition script = project.Bind(copy);
        foreach (string name in project.ConnectionOnly)
        {
            string port = ScriptInputPorts.Name(name);
            if (call.Inputs?.ContainsKey(port) == true)
            {
                throw new FormatException("custom.connectionOnly");
            }
        }
        return script;
    }
}
