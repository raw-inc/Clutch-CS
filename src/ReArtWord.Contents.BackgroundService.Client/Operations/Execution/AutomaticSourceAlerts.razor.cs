using Microsoft.AspNetCore.Components;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;

namespace ReArtWord.Contents.BackgroundService.Client.Operations.Execution;

/// <summary>自動開始の設定と、選択した Peer が待ち受けを確認できない理由を並べて表示します。</summary>
// 抑制理由: Razor が生成する公開宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開コンポーネントと同じ型を構成するため。")]
public sealed partial class AutomaticSourceAlerts
{
    /// <summary>待ち受けの開始または引き継ぎを確認中のノードです。</summary>
    // 抑制理由: Peer の切り替えや診断の更新時に Blazor が一覧を差し替えます。
    [Parameter, EditorRequired, System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW170", Justification = "再描画時に最新の一覧を受け取るため、Parameter の setter が必要です。")]
    public IReadOnlyList<AutomaticSourceProblem> Problems
    {
        get; set;
    } = [];

    /// <summary>診断を報告した Peer の ID です。</summary>
    [Parameter]
    public string? PeerId
    {
        get; set;
    }
}
