using ReArtWord.Contents.BackgroundService.Contracts.Scripting;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>タブの所属と選択だけを管理します。分割してもファイルの本文やエディタは複製しません。</summary>
internal sealed class CustomSourceTabs
{
    /// <summary>ファイルごとの停止点と表示先です。</summary>
    internal sealed record Tab(string Path)
    {
        internal int Pane
        {
            get; set;
        }

        internal List<int> Points
        {
            get;
        } = [];

        internal CustomCodeBuffer? Buffer
        {
            get; set;
        }
    }

    private readonly List<Tab> tabs = [];
    private readonly Dictionary<int, Tab> visible = [];

    internal IReadOnlyList<Tab> Opened => tabs;

    internal int Count
    {
        get; private set;
    } = 1;

    internal int Selected
    {
        get; set;
    }

    internal Tab? Current => visible.GetValueOrDefault(Selected);

    /// <summary>既存の表示を維持し、初回のみメインファイルを開きます。</summary>
    internal void Sync(ScriptAnalysisRequest source)
    {
        string entry = ScriptFiles.Entry(source.Language);
        foreach (Tab tab in tabs.Where(tab => !string.Equals(tab.Path, entry, StringComparison.Ordinal) && source.Files?.ContainsKey(tab.Path) != true).ToArray())
        {
            Close(tab);
        }
        if (tabs.Count == 0)
        {
            Open(entry);
        }
    }

    /// <summary>ファイルが既に開かれている場合はその領域へ移ります。</summary>
    internal void Open(string path)
    {
        Tab? tab = tabs.Find(item => string.Equals(item.Path, path, StringComparison.Ordinal));
        if (tab is null)
        {
            tab = new(path) { Pane = Selected };
            tabs.Add(tab);
        }
        Selected = tab.Pane;
        visible[Selected] = tab;
    }

    /// <summary>非表示のタブも移動後に再利用できるよう、インスタンスをそのまま引き継ぎます。</summary>
    internal void Move(Tab tab, int pane)
    {
        int previous = tab.Pane;
        tab.Pane = pane;
        Restore(previous, tab);
        Open(tab.Path);
    }

    /// <summary>タブを閉じてもプロジェクトからは削除しません。</summary>
    internal void Close(Tab tab)
    {
        tabs.Remove(tab);
        Restore(tab.Pane, tab);
    }

    /// <summary>空いた領域で最後に残ったファイルを選びます。</summary>
    private void Restore(int pane, Tab previous)
    {
        if (visible.GetValueOrDefault(pane) == previous)
        {
            visible.Remove(pane);
            if (tabs.LastOrDefault(item => item.Pane == pane) is { } next)
            {
                visible[pane] = next;
            }
        }
    }

    /// <summary>表示中のタブ以外はエディタを破棄せずに隠します。</summary>
    /// <returns>表示先の領域、非表示なら負数です。</returns>
    internal int Position(Tab tab) => visible.GetValueOrDefault(tab.Pane) == tab ? tab.Pane
                                                                                 : -1;

    /// <summary>分割時には未表示のファイルを優先し、統合時には選択中のファイルを残します。</summary>
    internal void Split(int count, IEnumerable<string> paths)
    {
        if (count is not (1 or 2 or 4 or 6))
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        Tab? current = Current;
        Count = count;
        foreach (Tab tab in tabs.Where(tab => count <= tab.Pane).ToArray())
        {
            Move(tab, count - 1);
        }
        for (int pane = 0; pane < count; pane++)
        {
            if (visible.ContainsKey(pane))
            {
                continue;
            }
            Tab? parked = tabs.Find(tab => Position(tab) < 0);
            if (parked is not null)
            {
                Move(parked, pane);
            }
            else if (paths.FirstOrDefault(path => !tabs.Exists(tab => string.Equals(path, tab.Path, StringComparison.Ordinal))) is { } file)
            {
                Selected = pane;
                Open(file);
            }
        }
        Selected = 0;
        if (current is not null)
        {
            Open(current.Path);
        }
    }
}
