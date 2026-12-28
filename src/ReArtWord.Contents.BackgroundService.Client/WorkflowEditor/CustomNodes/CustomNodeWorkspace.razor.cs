using Microsoft.AspNetCore.Components;
using System.Text.Json;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Values;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>コード定義の編集、型検査、配置先とは独立した試験をまとめます。</summary>
// 抑制理由: Razor が生成する公開コンポーネントの宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と一致させます。")]
public sealed partial class CustomNodeWorkspace
{
    /// <summary>このブラウザーで試験機能を使えるかです。</summary>
    [Parameter]
    public bool Experimental
    {
        get; set;
    }

    /// <summary>親画面が文書を操作中かです。</summary>
    [Parameter]
    public bool Busy
    {
        get; set;
    }

    /// <summary>共有を伴わない保存かです。</summary>
    [Parameter]
    public bool Local
    {
        get; set;
    }

    /// <summary>保存後の反映を要求するかです。</summary>
    [Parameter]
    public bool Apply
    {
        get; set;
    }

    /// <summary>ワークフロー一覧を開閉します。</summary>
    [Parameter]
    public EventCallback ToggleList
    {
        get; set;
    }

    /// <summary>通常の版管理を通して保存します。</summary>
    [Parameter]
    public EventCallback Save
    {
        get; set;
    }

    /// <summary>解析後に文書を検証します。</summary>
    [Parameter]
    public EventCallback Validate
    {
        get; set;
    }

    /// <summary>保存済みの版を反映する前に影響を確認します。</summary>
    [Parameter]
    public EventCallback Activate
    {
        get; set;
    }

    /// <summary>次に保存する版の反映方法を選びます。</summary>
    [Parameter]
    public EventCallback SaveOptions
    {
        get; set;
    }

    /// <summary>出力や削除を開きます。</summary>
    [Parameter]
    public EventCallback Tools
    {
        get; set;
    }

    /// <summary>共同編集と競合確認を開きます。</summary>
    [Parameter]
    public EventCallback Collaborate
    {
        get; set;
    }

    private static readonly int[] layouts = [1, 2, 4, 6];
    private CustomNodeEditorSession session = null!;
    private CustomNodeTrialClient trials = null!;
    private CustomNodeTestSuite tests = null!;
    private string? requestedPeer, problem, dragged, original, packageProblem;
    private string pending = string.Empty;
    private bool saving, hideFiles, hideInspector, hideOutput, fileDialog, deleting;
    private string output = "results";
    private CustomNodeProject Project => session.Project;
    private ScriptContract? Contract => Project.Analysis?.Contract ?? Project.Analysis?.SuggestedContract;
    private CustomSourceTabs Tabs => session.Tabs;
    private IReadOnlyList<PeerInfo> Peers => Connection.Current?.Peers ?? [];
    private PeerInfo? Target => Peers.FirstOrDefault(item => string.Equals(item.PeerId, requestedPeer ?? Model.PeerId, StringComparison.Ordinal));
    private bool Locked => Busy || saving || trials.Running || !Experimental || Model.Locks.Node(Model.Draft.Document.Id, Model.Draft.Document.Nodes[0].Id);
    private bool CanRun => !Model.HasInvalidInputs && !Locked && !Local && Connection.Connected && Target?.Status is EPeerStatus.Ready or EPeerStatus.Degraded;
    private string[] Breakpoints => Tabs.Opened.SelectMany(tab => tab.Points.Select(line => FormattableString.Invariant($"{tab.Path}:{line}"))).ToArray();

    /// <summary>新しいタブのテスト値は空から始めます。</summary>
    protected override void OnInitialized()
    {
        tests = new(Storage, Model.ClusterId, Model.Draft.Document.Id);
        session = new(Model, Api, tests);
        trials = new(Api);
        session.Sync();
    }

    /// <summary>実行先のライブラリと、このブラウザーに残したケースを別々に読み込みます。</summary>
    /// <returns>参照一覧の取得です。</returns>
    // 抑制理由: Blazor の初期化コールバックで UiCancellation を使用します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW510", Justification = "Blazor の初期化コールバックで UiCancellation を使用します。")]
    protected override Task OnInitializedAsync() => Task.WhenAll(PackagesAsync(UiCancellation), tests.LoadAsync(UiCancellation));

    /// <summary>共同編集や復元で置き換わった文書を反映します。</summary>
    protected override void OnParametersSet() => session.Sync();

    /// <summary>取得できない環境を、依存関係のない環境と区別します。</summary>
    /// <returns>表示の更新です。</returns>
    private async Task PackagesAsync(CancellationToken cancellationToken = default)
    {
        packageProblem = null;
        if (!session.Readable || Target is not { } peer || Local || !Experimental)
        {
            return;
        }
        try
        {
            await session.PackagesAsync(peer.PeerId, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            packageProblem = Ui["custom.packagesUnavailable"];
        }
    }

    /// <summary>別のローカル実行環境に自動で切り替えず、明示的な実行先を維持します。</summary>
    /// <returns>選択した実行先の参照一覧です。</returns>
    private async Task ChooseAsync(ChangeEventArgs args, CancellationToken cancellationToken = default)
    {
        requestedPeer = args.Value?.ToString();
        trials.Reset();
        await PackagesAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>入力途中のファイルを確定し、選んだ Peer でのみ契約を確認します。</summary>
    /// <returns>保存、検証、または試験の終了です。</returns>
    private async Task ExecuteAsync(string action, Guid? caseId = null, CancellationToken cancellationToken = default)
    {
        if (Locked)
        {
            return;
        }
        problem = null;
        bool suite = action is "cases";
        bool testing = suite || action is "test" or "debug";
        saving = true;
        try
        {
            if (!await session.FlushAsync(cancellationToken).ConfigureAwait(true))
            {
                problem = Ui["custom.finishInput"];
                return;
            }
            if (Model.HasInvalidInputs)
            {
                return;
            }
            bool save = action is "save";
            if (!save || Project.Analysis?.Contract is null)
            {
                if (Target is not { } peer || Local)
                {
                    problem = Ui["custom.peerRequired"];
                    return;
                }
                ScriptAnalysis? report = await session.AnalyzeAsync(peer, cancellationToken).ConfigureAwait(true);
                if (report is null || Target?.InstanceId != peer.InstanceId)
                {
                    problem = Ui["custom.changed"];
                    return;
                }
                if (report.Contract is null || report.Diagnostics.Count != 0)
                {
                    output = "problems";
                    hideOutput = false;
                    return;
                }
            }
            if (testing && Target is { } selected && Model.ClusterId is { } cluster)
            {
                hideOutput = false;
                if (suite)
                {
                    // 途中の共同編集で、ケースごとに異なるコードが実行されないようにします。
                    CustomNodeProject version = Project;
                    await tests.RunAsync(version.Analysis!.Contract!, selected.PeerId, caseId, (values, token) =>
                        trials.ExecuteAsync(version, cluster, selected, values, null, StateHasChanged, token), StateHasChanged, cancellationToken).ConfigureAwait(true);
                    return;
                }
                output = "results";
                string[]? points = action switch { "debug" => Breakpoints, _ => null };
                await trials.RunAsync(Project, cluster, selected, points, OnPause, cancellationToken).ConfigureAwait(true);
                output = "results";
            }
            else if (save)
            {
                await Save.InvokeAsync().ConfigureAwait(true);
            }
            else
            {
                await Validate.InvokeAsync().ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or JsonException)
        {
            problem = Ui["custom.invalidInput"];
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JSException or OperationCanceledException)
        {
            problem = UiError.From(exception) is null ? Ui["custom.unconfirmed"]
                                                      : Ui.DeferredException(exception)();
        }
        finally
        {
            saving = false;
        }
    }

    /// <summary>デバッグで停止したファイルを対応するグループで開きます。</summary>
    private void OnPause()
    {
        if (trials.Pause is { } pause && session.Paths.Contains(pause.File, StringComparer.Ordinal))
        {
            Tabs.Open(pause.File);
            output = "locals";
            hideOutput = false;
        }
        StateHasChanged();
    }

    /// <summary>応答が不明でも操作を自動で再試行しません。</summary>
    /// <returns>現在の停止回への指示の受付です。</returns>
    private async Task ControlAsync(string action, CancellationToken cancellationToken = default)
    {
        try
        {
            bool stop = action is "stop";
            if (stop && tests.Active is not null)
            {
                tests.Stop();
                if (!trials.Running)
                {
                    return;
                }
            }
            if (!await trials.ControlAsync(action, cancellationToken).ConfigureAwait(true))
            {
                problem = Ui["custom.controlFailed"];
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            problem = Ui["custom.unconfirmed"];
        }
    }

    /// <summary>ファイル名の変更・削除はメインファイル以外が対象です。</summary>
    private void EditPath(string? file, bool remove)
    {
        original = file;
        deleting = remove;
        pending = file ?? Project.Source.Language switch { "csharp" => "Logic/Helper.cs", "python" => "logic/helper.py", _ => "logic/helper.mjs" };
        fileDialog = true;
    }

    /// <summary>入力した仮想パスの変更を一度だけ草稿へ反映します。</summary>
    private void CommitFile()
    {
        if (Locked)
        {
            return;
        }
        string? next = deleting ? null
                                : pending.Trim();
        if (!session.FileChange(original, next))
        {
            problem = Ui["custom.invalidPath"];
            return;
        }
        problem = null;
        trials.Reset();
        fileDialog = false;
    }

    /// <summary>エディタの分割数とパネルの表示を調整します。</summary>
    private void Layout(ChangeEventArgs args)
    {
        int count = int.Parse(args.Value!.ToString()!, System.Globalization.CultureInfo.InvariantCulture);
        Tabs.Split(count, session.Paths);
        hideOutput = 4 <= count;
    }

    /// <summary>ファイル移動ではなく既存のタブだけを別の領域へ移します。</summary>
    private void Drop(int pane)
    {
        if (dragged is not null)
        {
            Tabs.Open(dragged);
            Tabs.Move(Tabs.Current!, pane);
            dragged = null;
        }
    }
}
