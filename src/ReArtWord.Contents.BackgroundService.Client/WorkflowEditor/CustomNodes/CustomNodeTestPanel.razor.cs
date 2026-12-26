using Microsoft.AspNetCore.Components;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Values;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>テスト一覧の入力欄、前回の結果、現在のソースに対する一致数を表示します。</summary>
// 抑制理由: Razor が生成する公開コンポーネントの宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と一致させます。")]
public sealed partial class CustomNodeTestPanel
{
    [CascadingParameter]
    private CustomNodeTestSuite Tests
    {
        get; set;
    } = null!;

    /// <summary>検証済みの端子と戻り値です。</summary>
    [Parameter]
    public ScriptContract? Contract
    {
        get; set;
    }

    /// <summary>現在の実行先です。過去の実行先は各結果に表示します。</summary>
    [Parameter]
    public string? Peer
    {
        get; set;
    }

    /// <summary>実行中など、入力を変更できない状態です。</summary>
    [Parameter]
    public bool Locked
    {
        get; set;
    }

    /// <summary>選択した Peer に試験を要求できるかです。</summary>
    [Parameter]
    public bool CanRun
    {
        get; set;
    }

    /// <summary>対象行を指定しない場合は全件を順番に実行します。</summary>
    [Parameter]
    public EventCallback<Guid?> Run
    {
        get; set;
    }

    /// <summary>処理中の試験と残りの開始を取り消します。</summary>
    [Parameter]
    public EventCallback Stop
    {
        get; set;
    }

    /// <summary>コードを実行せず端子の型を更新します。</summary>
    [Parameter]
    public EventCallback Check
    {
        get; set;
    }

    private CustomNodeTestCase? removing;
    private int removingNumber;
    private bool Disabled => Locked || !Tests.CanEdit;
    private bool Runnable => CanRun && !Disabled && Tests.StorageProblem is null;
    private bool PreviousOnly => Tests.Cases.Count != 0 && Tests.Cases.All(item => Tests.Status(item) is "custom.sourceChanged" or "custom.caseChanged");
    private int Matched => Tests.Cases.Count(item => Tests.Status(item) is "custom.passed");

    /// <summary>文字列と構造化した値を混同しないための入力例です。</summary>
    /// <returns>端子の型に応じた表記です。</returns>
    private string Hint(ValueTypeDefinition type) => type.Type switch
    {
        "binary" => "Base64",
        "any" or "array" or "object" or "dictionary" => "JSON",
        _ => Ui["port.type." + type.Type],
    };

    /// <summary>削除対象を確認画面に固定します。</summary>
    private void Confirm(CustomNodeTestCase item, int number)
    {
        removing = item;
        removingNumber = number;
    }

    /// <summary>指定したケースだけを、このブラウザーの一覧から削除します。</summary>
    /// <returns>削除後の一覧の保存です。</returns>
    private async Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (removing is { } item && !Disabled)
        {
            removing = null;
            await Tests.EditAsync(item, true, cancellationToken).ConfigureAwait(true);
        }
    }
}
