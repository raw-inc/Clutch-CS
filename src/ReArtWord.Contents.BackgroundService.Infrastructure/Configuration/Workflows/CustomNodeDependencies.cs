using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Values;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;

/// <summary>定義を差し替えてから配置先の再コンパイルに失敗すると、次の入力を処理できません。
/// 保存中の配線に加えて、保存後も旧版で動く Workflow の配線を反映前に照合します。</summary>
internal static class CustomNodeDependencies
{
    /// <summary>同じ端子を持つ版の更新では全 Workflow を読み直しません。</summary>
    /// <returns>更新前に修正が必要な配置先と端子です。</returns>
    internal static async Task<IReadOnlyList<ValidationIssue>> CheckAsync(IDurableRepository repository, WorkflowDefinition? previous, WorkflowDefinition? replacement, CancellationToken cancellationToken = default)
    {
        if (previous?.IsCustomNode != true)
        {
            return [];
        }
        CustomNodeProject prior = CustomNodeProject.Read(previous);
        CustomNodeProject? next = replacement is null ? null
                                                      : CustomNodeProject.Read(replacement);
        if (next is not null && string.Equals(ContractJson.Hash(prior.Analysis?.Contract), ContractJson.Hash(next.Analysis?.Contract), StringComparison.Ordinal)
            && !next.ConnectionOnly.Except(prior.ConnectionOnly, StringComparer.Ordinal).Any())
        {
            return [];
        }
        string call = CustomNodeProject.CallType(previous.Id);
        HashSet<ValidationIssue> issues = [];
        foreach (string scope in new[] { "workflows", "workflow.activation" })
        {
            foreach (DurableEntry entry in await repository.ListAsync(scope, cancellationToken).ConfigureAwait(false))
            {
                if (entry.Value?.Json.Deserialize<StoredWorkflow>()?.Definition is not { } consumer)
                {
                    continue;
                }
                foreach (NodeDefinition node in consumer.Nodes.Where(node => string.Equals(node.Type, call, StringComparison.Ordinal)))
                {
                    if (next is null)
                    {
                        issues.Add(new("custom.inUse", $"Workflow「{consumer.Name}」({consumer.Id}) の {node.Id} がこの定義を使用しています。", node.Id, consumer.Id));
                        continue;
                    }
                    foreach (string port in Affected(consumer, node, prior.Analysis!.Contract!, next))
                    {
                        issues.Add(new("custom.portInUse", $"Workflow「{consumer.Name}」({consumer.Id}) の {node.Id} で端子「{port}」の入力または配線を確認してください。", node.Id, port));
                    }
                }
            }
        }
        return issues.ToArray();
    }

    /// <summary>既定値は未接続時だけ使うため、値を渡している端子では必須・任意の切替だけなら配線を維持できます。</summary>
    /// <returns>削除・型変更・接続限定への切替、または必須の追加で使えなくなる端子です。</returns>
    private static IEnumerable<string> Affected(WorkflowDefinition parent, NodeDefinition node, ScriptContract previous, CustomNodeProject next)
    {
        ScriptContract contract = next.Analysis!.Contract!;
        HashSet<string> connected = parent.Wires.Where(wire => string.Equals(wire.ToNode, node.Id, StringComparison.Ordinal))
            .Select(wire => wire.ToPort).ToHashSet(StringComparer.Ordinal);
        foreach (string name in previous.Arguments.Keys.Union(contract.Arguments.Keys, StringComparer.Ordinal))
        {
            string port = ScriptInputPorts.Name(name);
            bool literal = node.Inputs?.ContainsKey(port) == true;
            contract.Arguments.TryGetValue(name, out ValueTypeDefinition? after);
            if (!literal && !connected.Contains(port))
            {
                if (after is { Optional: false })
                {
                    yield return name;
                }
            }
            else if (after is null || !previous.Arguments.TryGetValue(name, out ValueTypeDefinition? before)
                || !string.Equals(ContractJson.Hash(before with { Optional = false }), ContractJson.Hash(after with { Optional = false }), StringComparison.Ordinal)
                || literal && next.ConnectionOnly.Contains(name, StringComparer.Ordinal))
            {
                yield return name;
            }
        }
        string result = "value";
        if (parent.Wires.Any(wire => string.Equals(wire.FromNode, node.Id, StringComparison.Ordinal) && string.Equals(wire.FromPort, result, StringComparison.Ordinal))
            && !string.Equals(ContractJson.Hash(previous.Result), ContractJson.Hash(contract.Result), StringComparison.Ordinal))
        {
            yield return result;
        }
    }
}
