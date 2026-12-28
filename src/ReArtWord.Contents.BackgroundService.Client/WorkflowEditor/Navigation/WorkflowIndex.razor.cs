using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Navigation;

/// <summary>取得済みの保存版を検索します。草稿の保全と読み込みは通常のタブ選択と同じ処理に任せます。</summary>
// 抑制理由: Razor が生成するコンポーネントの公開範囲に合わせます。
[SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開部分クラスです。")]
public sealed partial class WorkflowIndex
{
    private static string EnterKey => "Enter";
    private string query = string.Empty;
    private string state = string.Empty;
    private string sort = string.Empty;

    /// <summary>現在のクラスターから読み込んだ一覧です。</summary>
    // 抑制理由: 親画面から取得済みの一覧を受け取ります。
    [Parameter, SuppressMessage("SourceQuality", "RAW170", Justification = "親が新しい一覧を渡すたびに参照を差し替えます。")]
    public IReadOnlyList<WorkflowListSummary> Items
    {
        get; set;
    } = [];

    /// <summary>処理中は開く操作を受け付けません。</summary>
    [Parameter]
    public bool Busy
    {
        get; set;
    }

    /// <summary>選択中のワークフローです。</summary>
    [Parameter]
    public string? SelectedId
    {
        get; set;
    }

    /// <summary>未取得のページが残っているかを示します。</summary>
    [Parameter]
    public bool HasMore
    {
        get; set;
    }

    /// <summary>選択したワークフローを開きます。</summary>
    [Parameter]
    public EventCallback<string> Open
    {
        get; set;
    }

    /// <summary>次のページを取得します。</summary>
    [Parameter]
    public EventCallback Next
    {
        get; set;
    }

    /// <summary>保存版を対象にし、タブの表示順や非表示設定は変更しません。</summary>
    /// <returns>条件に一致したワークフローです。</returns>
    private IEnumerable<WorkflowListSummary> Results()
    {
        string term = query.Trim();
        IEnumerable<WorkflowListSummary> items = Items.Where(item =>
            (state.Length == 0 || (!item.IsCustomNode && !item.IsDashboard && item.Enabled == (state.Equals("on", StringComparison.Ordinal)))) &&
            (item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || item.Id?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));
        return sort switch
        {
            "name" => items.OrderBy(item => item.Name, StringComparer.CurrentCulture),
            "size" => items.OrderByDescending(item => item.NodeCount),
            _ => items
        };
    }

    /// <summary>検索欄で Enter を押すと、表示中の先頭の候補を開きます。</summary>
    /// <returns>開く操作の完了です。</returns>
    // 抑制理由: 親画面で読み込みのキャンセルを管理します。
    [SuppressMessage("SourceQuality", "RAW510", Justification = "親のイベントを呼び出し、読み込みは親の寿命に合わせます。")]
    private Task SearchKeyAsync(KeyboardEventArgs args, WorkflowListSummary[] results)
    {
        if (!Busy && args.Key.Equals(EnterKey, StringComparison.Ordinal) && results.FirstOrDefault()?.Id is { } id)
        {
            return Open.InvokeAsync(id);
        }
        return Task.CompletedTask;
    }
}
