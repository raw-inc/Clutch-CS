using System.Text.Json;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>同じブラウザーで同じ定義を開いたときだけ、ケースと直近の実測値を復元します。</summary>
internal sealed class CustomNodeTestSuite(BrowserStorage storage, string? clusterId, string definitionId)
{
    private readonly List<CustomNodeTestCase> cases = [];
    private readonly string key = "contents.editor.tests.v1." + ContractJson.Hash(new { clusterId, definitionId });
    private string? stored;
    private Task writing = Task.CompletedTask;
    private readonly HashSet<Guid> edited = [];
    private bool stopping;
    private Guid? invalid;
    private static string Conflict => "custom.testConflict";

    internal IReadOnlyList<CustomNodeTestCase> Cases => cases;

    internal Guid? Active
    {
        get; private set;
    }

    internal bool Loaded
    {
        get; private set;
    }

    internal string? StorageProblem
    {
        get; private set;
    }

    internal bool CanEdit => Loaded && !string.Equals(StorageProblem, Conflict, StringComparison.Ordinal) && Active is null;

    internal bool Stopping => stopping;

    internal string? Source
    {
        get; private set;
    }

    internal bool HasChanges => cases.Exists(item => Changed(item));

    /// <summary>日時や表示名ではなく、入口と全補助ファイル、解析に使う明示型を照合します。</summary>
    internal void Observe(ScriptAnalysisRequest request) => Source = ContractJson.Hash(request);

    /// <summary>同じ内容に戻した場合は以前の結果を再び参照できます。</summary>
    /// <returns>実行したコードと現在の内容が異なるかです。</returns>
    internal bool Changed(CustomNodeTestCase item) => item.Result is { } last && !string.Equals(last.Source, Source, StringComparison.Ordinal);

    /// <summary>未実行や結果不明を不一致と区別し、編集前の一致を現在の合格数には含めません。</summary>
    /// <returns>各行に表示する状態の翻訳キーです。</returns>
    internal string Status(CustomNodeTestCase item)
    {
        if (invalid == item.Id)
        {
            return "custom.testInvalid";
        }
        if (Active == item.Id)
        {
            return "custom.running";
        }
        if (item.Result is not { } result)
        {
            return "custom.notTested";
        }
        if (Changed(item))
        {
            return "custom.sourceChanged";
        }
        if (edited.Contains(item.Id))
        {
            return "custom.caseChanged";
        }
        return result.Matched switch { true => "custom.passed", false => "custom.failed", _ => "custom.noVerdict" };
    }

    /// <summary>取得できなかった保存先を空のテストで上書きしません。</summary>
    /// <returns>保存データの読み込みです。</returns>
    internal async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        Loaded = false;
        await writing.ConfigureAwait(true);
        try
        {
            string? text = await storage.ReadTextAsync(key, cancellationToken: cancellationToken).ConfigureAwait(true);
            CustomNodeTestCase[] items = text is null ? []
                                                      : JsonSerializer.Deserialize<CustomNodeTestCase[]>(text, ContractJson.Options) ?? throw new JsonException();
            HashSet<Guid> seen = [];
            foreach (CustomNodeTestCase item in items)
            {
                if (item is null || item.Id == Guid.Empty || !seen.Add(item.Id) || item.Inputs is null || item.Inputs.Values.Any(value => value is null)
                    || item.Expected is null || item.ExceptionType is null || item.Result is { Conditions: null } or { Actual: null } or { Source: null })
                {
                    throw new JsonException();
                }
            }
            cases.Clear();
            cases.AddRange(items);
            edited.Clear();
            foreach (CustomNodeTestCase item in cases)
            {
                TrackEdit(item);
            }
            stored = text;
            invalid = null;
            StorageProblem = null;
            Loaded = true;
        }
        catch (Exception exception) when (exception is JSException or JsonException or InvalidOperationException)
        {
            StorageProblem = "custom.testReadFailed";
        }
    }

    /// <summary>端子の変更後も元の入力を残し、削除は利用者が指定した行に限定します。</summary>
    /// <returns>このブラウザーへの保存です。</returns>
    internal Task EditAsync(CustomNodeTestCase item, bool remove = false, CancellationToken cancellationToken = default)
    {
        if (!CanEdit)
        {
            return Task.CompletedTask;
        }
        int index = cases.FindIndex(current => current.Id == item.Id);
        if (index < 0 && !remove)
        {
            cases.Add(item);
            TrackEdit(item);
        }
        else if (0 <= index)
        {
            if (remove)
            {
                cases.RemoveAt(index);
                edited.Remove(item.Id);
            }
            else
            {
                cases[index] = item;
                TrackEdit(item);
            }
        }
        invalid = null;
        return SaveAsync(cancellationToken);
    }

    /// <summary>デバッグ状態の照会などで画面を描き直すたびに、全ケースの入力を再計算しないようにします。</summary>
    private void TrackEdit(CustomNodeTestCase item)
    {
        if (item.Result is { } result && !string.Equals(result.Conditions, item.Fingerprint(), StringComparison.Ordinal))
        {
            edited.Add(item.Id);
        }
        else
        {
            edited.Remove(item.Id);
        }
    }

    /// <summary>入力を確定した直後の実行操作と書き込み順が逆転しないようにします。</summary>
    /// <returns>先行する書き込みを含めた完了です。</returns>
    internal Task SaveAsync(CancellationToken cancellationToken = default)
        => writing = StoreAsync(writing, cancellationToken);

    /// <summary>別タブと競合した場合は古い値で上書きせず、再読み込みを促します。</summary>
    /// <returns>保存結果の反映です。</returns>
    private async Task StoreAsync(Task prior, CancellationToken cancellationToken = default)
    {
        await prior.ConfigureAwait(true);
        if (!Loaded || string.Equals(StorageProblem, Conflict, StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            string text = JsonSerializer.Serialize(cases, ContractJson.Options);
            if (!await storage.ReplaceEditorDataAsync(key, stored, text, cancellationToken).ConfigureAwait(true))
            {
                StorageProblem = Conflict;
                return;
            }
            stored = text;
            StorageProblem = null;
        }
        catch (Exception exception) when (exception is JSException or JsonException or InvalidOperationException)
        {
            StorageProblem = "custom.testWriteFailed";
        }
    }

    /// <summary>キャンセルした試験の次のケースを開始しません。</summary>
    internal void Stop() => stopping = true;

    /// <summary>全件を同じコードと実行先で順に処理します。開始後に確認が途絶えた結果を再実行しません。</summary>
    /// <returns>完了を確認したケースまでの結果と、停止した位置です。</returns>
    internal async Task RunAsync(ScriptContract contract, string peer, Guid? selected, Func<IReadOnlyDictionary<string, NodeValue>, CancellationToken, Task<ScriptTrialState>> execute, Action changed, CancellationToken cancellationToken = default)
    {
        if (!CanEdit || Source is not { } source)
        {
            return;
        }
        invalid = null;
        stopping = false;
        try
        {
            foreach (CustomNodeTestCase item in cases.Where(item => selected is null || selected == item.Id).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopping || StorageProblem is not null)
                {
                    break;
                }
                IReadOnlyDictionary<string, NodeValue> inputs;
                NodeValue? expected = null;
                try
                {
                    if (item.Inputs.Keys.Any(name => !contract.Arguments.ContainsKey(name)))
                    {
                        invalid = item.Id;
                        return;
                    }
                    inputs = CustomNodeTestValues.Arguments(contract, item.Inputs);
                    if (!item.Throws)
                    {
                        expected = CustomNodeTestValues.Parse(contract.Result, item.Expected);
                    }
                }
                catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
                {
                    invalid = item.Id;
                    return;
                }

                // 実行後にタブを閉じても、前回の成功が今回の結果として残らないようにします。
                Active = item.Id;
                edited.Remove(item.Id);
                int index = cases.IndexOf(item);
                cases[index] = item with { Result = new(source, item.Fingerprint(), peer, DateTimeOffset.UtcNow, string.Empty, null) };
                await SaveAsync(cancellationToken).ConfigureAwait(true);
                changed();
                if (stopping || StorageProblem is not null)
                {
                    return;
                }
                ScriptTrialState state = await execute(inputs, cancellationToken).ConfigureAwait(true);
                CustomNodeTestResult result = CustomNodeTestValues.Compare(item, expected, state, source, peer);
                cases[index] = item with { Result = result };
                await SaveAsync(cancellationToken).ConfigureAwait(true);
                if (result.Matched is null)
                {
                    break;
                }
            }
        }
        finally
        {
            Active = null;
            stopping = false;
        }
    }
}
