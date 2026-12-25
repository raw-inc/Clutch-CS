using Microsoft.AspNetCore.Components;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Fields;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>配置時の入力方法と、動的言語で推定できない型を編集します。</summary>
// 抑制理由: Razor が生成する公開コンポーネントの宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と一致させます。")]
public sealed partial class CustomNodeSettings
{
    /// <summary>編集中の定義です。</summary>
    [Parameter]
    public CustomNodeProject Project
    {
        get; set;
    } = default!;

    /// <summary>設定の変更が禁止されているかです。</summary>
    [Parameter]
    public bool Locked
    {
        get; set;
    }

    /// <summary>設定変更を草稿へ通知します。</summary>
    [Parameter]
    public EventCallback<CustomNodeProject> Changed
    {
        get; set;
    }

    private bool preview;
    private ScriptContract? suggestions;
    private string? entryCode;

    /// <summary>型を一つ指定すると解析が無効になるので、入口を編集するまでは残りの引数にも続けて指定できます。</summary>
    protected override void OnParametersSet()
    {
        if (Contract is not null || !string.Equals(entryCode, Project.Source.Code, StringComparison.Ordinal))
        {
            suggestions = Contract;
            entryCode = Project.Source.Code;
        }
    }

    private JsonNode? ManualTypes => Project.Source.ManualContract.ValueKind == JsonValueKind.Object ? JsonNode.Parse(Project.Source.ManualContract.GetRawText())
                                                                                                     : null;

    /// <summary>型を指定した時点で以前の解析結果を無効にします。</summary>
    /// <returns>草稿への変更通知です。</returns>
    private Task SelectTypeAsync(string? argument, ChangeEventArgs args, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonObject manual = ScriptTypeChoices.Choose(ManualTypes, argument, args.Value?.ToString());
        JsonElement contract = JsonSerializer.SerializeToElement(manual, ContractJson.Options);
        return Changed.InvokeAsync(Project with { Source = Project.Source with { ManualContract = contract }, Analysis = null });
    }

    private static string InputKey => "custom.contract";
    private ScriptContract? Contract => Project.Analysis?.Contract ?? Project.Analysis?.SuggestedContract;
    private string Entry => ScriptFiles.Entry(Project.Source.Language);
    private string Manual => Model.ReadInput(InputKey) ?? (Project.Source.ManualContract.ValueKind == JsonValueKind.Undefined ? string.Empty
                                                                                                                              : Project.Source.ManualContract.GetRawText());

    /// <summary>存在しなくなった引数は利用者が確認してから一覧から外します。</summary>
    /// <returns>入力設定の更新です。</returns>
    private Task SetConnectionAsync(string name, bool required, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HashSet<string> connections = new(Project.ConnectionOnly, StringComparer.Ordinal);
        if (required)
        {
            connections.Add(name);
        }
        else
        {
            connections.Remove(name);
        }
        return Changed.InvokeAsync(Project with { ConnectionOnly = connections.Order(StringComparer.Ordinal).ToArray() });
    }

    /// <summary>明示型の変更後は、入力と戻り値の対応を再解析します。</summary>
    /// <returns>型設定の変更です。</returns>
    private Task ManualAsync(ChangeEventArgs args, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? json = args.Value?.ToString();
        try
        {
            JsonElement contract = default;
            if (!string.IsNullOrWhiteSpace(json))
            {
                contract = JsonSerializer.Deserialize<JsonElement>(json, ContractJson.Options);
                if (contract.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException();
                }
            }
            Model.SetInput(InputKey, null);
            return Changed.InvokeAsync(Project with { Source = Project.Source with { ManualContract = contract }, Analysis = null });
        }
        catch (JsonException)
        {
            Model.SetInput(InputKey, json);
            return Task.CompletedTask;
        }
    }
}
