using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Documents;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting.Packages;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>編集中の文書と実行先を固定し、別タブや別の版に検査結果を持ち越しません。</summary>
internal sealed class CustomNodeEditorSession(EditorDocument model, ManagementApi api, CustomNodeTestSuite? tests = null)
{
    private WorkflowDefinition? document;
    private CustomNodeProject? project;
    private int packageQuery;

    internal CustomSourceTabs Tabs
    {
        get;
    } = new();

    internal bool Readable => project is not null;

    internal CustomNodeProject Project => project ?? throw new InvalidOperationException();

    internal string Entry => ScriptFiles.Entry(Project.Source.Language);

    internal IEnumerable<string> Paths => Project.Source.Files!.Keys.Order(StringComparer.Ordinal).Prepend(Entry);

    internal ScriptPackageEnvironmentInfo? Environment
    {
        get; private set;
    }

    /// <summary>外部で変更された文書だけを読み直します。</summary>
    internal void Sync()
    {
        WorkflowDefinition next = model.Draft.Document;
        if (ReferenceEquals(document, next))
        {
            return;
        }

        // インポートや共同編集で不完全な草稿を開いたときも、一覧へ戻れる状態を残します。
        document = next;
        project = null;
        try
        {
            CustomNodeProject candidate = CustomNodeProject.Read(next);
            if (candidate.Source?.Files is null || candidate.ConnectionOnly is null || !ScriptFiles.Valid(candidate.Source)
                || candidate.Analysis is { Diagnostics: null } or { Contract: { Arguments: null } or { Result: null } })
            {
                return;
            }
            project = candidate;
            tests?.Observe(candidate.Source);
            Tabs.Sync(candidate.Source);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            project = null;
        }
    }

    /// <summary>共同編集、保護、Undo、復元に使用する文書を更新します。</summary>
    internal void Change(CustomNodeProject edited)
    {
        if (!ReferenceEquals(document, model.Draft.Document))
        {
            return;
        }
        model.ChangeNode(document.Nodes[0].Id, node => node with { Settings = JsonSerializer.SerializeToElement(edited, ContractJson.Options) });
        Sync();
    }

    /// <summary>入口と補助ファイルを一つの仮想ツリーとして扱います。</summary>
    /// <returns>指定されたファイルの本文です。</returns>
    internal string Code(string path) => model.ReadInput("custom.file/" + path) ?? (string.Equals(path, Entry, StringComparison.Ordinal) ? Project.Source.Code
                                                                                                                                         : Project.Source.Files![path]);

    /// <summary>コード変更後は以前の解析結果で実行させません。</summary>
    internal void Edit(string path, string text)
    {
        if (!Paths.Contains(path, StringComparer.Ordinal) || string.Equals(Code(path), text, StringComparison.Ordinal))
        {
            return;
        }
        ScriptAnalysisRequest source = Project.Source;
        if (string.Equals(path, Entry, StringComparison.Ordinal))
        {
            source = source with { Code = text };
        }
        else
        {
            Dictionary<string, string> files = new(source.Files!, StringComparer.Ordinal) { [path] = text };
            source = source with { Files = files };
        }

        // サイズを超えた入力もローカルには残し、直前の有効なコードで試験や保存を続けないようにします。
        string key = "custom.file/" + path;
        if (!ScriptFiles.Valid(source))
        {
            model.SetInput(key, text);
            return;
        }
        model.SetInput(key, null);
        Change(Project with { Source = source, Analysis = null });
    }

    /// <summary>ファイルの追加・移動・削除で参照先を勝手に書き換えません。</summary>
    /// <returns>パスが有効で変更できたかです。</returns>
    internal bool FileChange(string? previous, string? next)
    {
        Dictionary<string, string> files = new(Project.Source.Files!, StringComparer.Ordinal);
        string? text = string.Empty;
        if (previous is not null && !files.Remove(previous, out text))
        {
            return false;
        }
        if (next is not null && !files.TryAdd(next, text))
        {
            return false;
        }
        ScriptAnalysisRequest source = Project.Source with { Files = files };
        if (!ScriptFiles.Valid(source))
        {
            return false;
        }
        string previousKey = "custom.file/" + previous;
        if (previous is not null && model.ReadInput(previousKey) is { } raw)
        {
            model.SetInput(previousKey, null);
            if (next is not null)
            {
                model.SetInput("custom.file/" + next, raw);
            }
        }
        Change(Project with { Source = source, Analysis = null });
        if (next is not null && Project.Source.Files!.ContainsKey(next))
        {
            Tabs.Open(next);
        }
        return true;
    }

    /// <summary>離脱直後の入力も検証対象へ取り込みます。IME の変換中は保存や実行を見合わせます。</summary>
    /// <returns>開いているすべてのタブの入力が確定したかです。</returns>
    internal async Task<bool> FlushAsync(CancellationToken cancellationToken = default)
    {
        foreach (CustomSourceTabs.Tab tab in Tabs.Opened.ToArray())
        {
            if (tab.Buffer is not null)
            {
                string? code = await tab.Buffer.ReadAsync(cancellationToken).ConfigureAwait(true);
                if (code is null || !ReferenceEquals(document, model.Draft.Document))
                {
                    return false;
                }
                Edit(tab.Path, code);
            }
        }
        return true;
    }

    /// <summary>テストと同じ Peer のパッケージだけを表示します。</summary>
    /// <returns>パッケージの照会です。</returns>
    internal async Task PackagesAsync(string peer, CancellationToken cancellationToken = default)
    {
        int query = ++packageQuery;
        Environment = null;
        ScriptPackageCatalog? catalog = await api.GetForPeerAsync<ScriptPackageCatalog>("/api/scripts/packages", peer, model.ClusterId, cancellationToken).ConfigureAwait(true);
        if (packageQuery != query || !Readable)
        {
            return;
        }
        Environment = Project.Source.Language switch
        {
            "csharp" => catalog?.Nuget,
            "javascript" => catalog?.Npm,
            _ => catalog?.Pip,
        };
    }

    /// <summary>待機中の共同編集で入力が変われば、届いた古い結果を破棄します。</summary>
    /// <returns>現在の入力に対応する解析結果です。</returns>
    internal async Task<ScriptAnalysis?> AnalyzeAsync(PeerInfo peer, CancellationToken cancellationToken = default)
    {
        WorkflowDefinition target = model.Draft.Document;
        ScriptAnalysisRequest source = Project.Source;
        ScriptAnalysis? report = await api.PostForPeerAsync<ScriptAnalysis>("/api/scripts/analyze", source, peer.PeerId, model.ClusterId, cancellationToken: cancellationToken).ConfigureAwait(true);
        if (!ReferenceEquals(target, model.Draft.Document) || report is null || !string.Equals(ContractJson.Hash(source), report.Fingerprint, StringComparison.Ordinal))
        {
            return null;
        }
        if (Project.Analysis is null || !string.Equals(ContractJson.Hash(Project.Analysis), ContractJson.Hash(report), StringComparison.Ordinal))
        {
            Change(Project with { Analysis = report });
        }
        return report;
    }
}
