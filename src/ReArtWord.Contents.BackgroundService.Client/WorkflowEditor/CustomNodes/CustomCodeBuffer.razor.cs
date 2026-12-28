using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>ファイルタブが閉じられるまで、一つの CodeMirror と編集履歴を保持します。</summary>
// 抑制理由: Razor が生成する公開コンポーネントの宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と一致させます。")]
public sealed partial class CustomCodeBuffer
{
    /// <summary>仮想パスです。</summary>
    [Parameter]
    public string Name
    {
        get; set;
    } = default!;

    /// <summary>解析に使用する言語です。</summary>
    [Parameter]
    public string Language
    {
        get; set;
    } = default!;

    /// <summary>草稿の本文です。</summary>
    [Parameter]
    public string Code
    {
        get; set;
    } = default!;

    /// <summary>表示先です。非表示時は負数です。</summary>
    [Parameter]
    public int Pane
    {
        get; set;
    }

    /// <summary>デバッグで停止した行です。</summary>
    [Parameter]
    public int Stopped
    {
        get; set;
    }

    /// <summary>デバッグまたはロック中の編集を防ぎます。</summary>
    [Parameter]
    public bool ReadOnly
    {
        get; set;
    }

    /// <summary>このファイルのブレークポイントです。</summary>
    [Parameter]
    public IReadOnlyList<int> Points
    {
        get; init;
    } = default!;

    /// <summary>入力が落ち着いたときの変更です。</summary>
    [Parameter]
    public EventCallback<string> Changed
    {
        get; set;
    }

    /// <summary>停止行の変更通知です。</summary>
    [Parameter]
    public EventCallback<int[]> Markers
    {
        get; set;
    }

    /// <summary>操作対象の領域を通知します。</summary>
    [Parameter]
    public EventCallback Focused
    {
        get; set;
    }

    private ElementReference input, marker;
    private IJSObjectReference? module, editor;
    private readonly SemaphoreSlim rendering = new(1, 1);
    private string? rendered;
    private readonly List<int> markers = [];
    private int stoppedLine;
    private bool locked;

    /// <summary>表示中のページの再描画は、本文か編集状態の変更があるときだけ渡します。</summary>
    /// <returns>エディタの準備完了です。</returns>
    // 抑制理由: Blazor の描画コールバックから画面の寿命を渡します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW510", Justification = "Blazor の描画コールバックから画面の寿命を渡します。")]
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await rendering.WaitAsync(UiCancellation).ConfigureAwait(true);
        try
        {
            // 隣のファイルの入力や試験結果の更新では、変更のないソースを JS へ送り直しません。
            if (ComponentDisposed || string.Equals(rendered, Code, StringComparison.Ordinal) && locked == ReadOnly && stoppedLine == Stopped && Points.SequenceEqual(markers))
            {
                return;
            }
            module ??= await JS.InvokeAsync<IJSObjectReference>("import", UiCancellation, "./custom-source.js").ConfigureAwait(true);
            editor ??= await module.InvokeAsync<IJSObjectReference>("attachSource", UiCancellation, input, marker, Language).ConfigureAwait(true);
            rendered = Code;
            locked = ReadOnly;
            stoppedLine = Stopped;
            markers.Clear();
            markers.AddRange(Points);
            await editor.InvokeVoidAsync("sync", UiCancellation, rendered, markers, stoppedLine, locked).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ComponentDisposed)
        {
        }
        finally
        {
            rendering.Release();
        }
    }

    /// <summary>試験開始時に、入力が確定していることを確認します。</summary>
    /// <returns>IME 変換中なら null です。</returns>
    internal async ValueTask<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (editor is null)
        {
            return Code;
        }
        try
        {
            return await editor.InvokeAsync<string?>("read", cancellationToken).ConfigureAwait(true);
        }
        catch (JSDisconnectedException)
        {
            return null;
        }
    }

    /// <summary>ブレークポイントをソースから分けて保持します。</summary>
    /// <returns>設定の更新です。</returns>
    private Task MarkerChangedAsync(ChangeEventArgs args, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string[] lines = (args.Value?.ToString() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        return Markers.InvokeAsync(lines.Select(line => int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
    }

    /// <summary>タブの終了時に監視と編集履歴を解放します。</summary>
    /// <returns>ブラウザー側の解放完了です。</returns>
    // 抑制理由: IAsyncDisposable の固定署名です。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW510", Justification = "IAsyncDisposable の固定署名です。")]
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(true);
        await rendering.WaitAsync().ConfigureAwait(true);
        try
        {
            if (editor is not null)
            {
                await editor.InvokeVoidAsync("dispose").ConfigureAwait(true);
                await editor.DisposeAsync().ConfigureAwait(true);
            }
            if (module is not null)
            {
                await module.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch (JSDisconnectedException)
        {
        }
        finally
        {
            rendering.Release();
            rendering.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
