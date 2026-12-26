using Microsoft.AspNetCore.Components;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>新規タブの作成時に、言語ごとに異なるメインファイルと関数名を表示します。</summary>
// 抑制理由: Razor が生成する公開コンポーネントの宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と一致させます。")]
public sealed partial class NewCustomNodeDialog
{
    /// <summary>入力を破棄して閉じます。</summary>
    [Parameter]
    public EventCallback Close
    {
        get; set;
    }

    /// <summary>入力した情報を持つ草稿を親画面へ渡します。</summary>
    [Parameter]
    public EventCallback<WorkflowDefinition> Create
    {
        get; set;
    }

    private static readonly string[] languages = ["csharp", "python", "javascript"];
    private string language = "csharp";
    private string name = string.Empty;
    private string category = "Custom";
    private bool Invalid => string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(category);

    /// <summary>既存の定義を編集する操作とは分け、常に新しい ID を発行します。</summary>
    /// <returns>文書の切り替え完了です。</returns>
    private async Task CreateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Invalid)
        {
            WorkflowDefinition document = CustomNodeTemplates.Create(name, category, language);
            await Close.InvokeAsync().ConfigureAwait(true);
            await Create.InvokeAsync(document).ConfigureAwait(true);
        }
    }
}
