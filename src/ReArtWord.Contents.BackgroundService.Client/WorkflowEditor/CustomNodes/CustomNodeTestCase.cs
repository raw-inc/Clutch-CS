using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>ブラウザーに保存する一件分の入力と期待値です。共有する CustomNodeProject には含めません。</summary>
internal sealed record CustomNodeTestCase(Guid Id, IReadOnlyDictionary<string, string> Inputs, bool Throws = false,
    string Expected = "", string ExceptionType = "", CustomNodeTestResult? Result = null)
{
    /// <summary>前回の実測値と比較した条件を識別します。未選択の期待値は判定に使いません。</summary>
    /// <returns>入力値と選択中の期待値の識別子です。</returns>
    internal string Fingerprint()
    {
        string expected = Throws ? ExceptionType.Trim()
                                 : Expected;
        return ContractJson.Hash(new { Inputs, Throws, Expected = expected });
    }

    /// <summary>引数の名前をキーにして、引数順を変更したときの取り違えを防ぎます。</summary>
    /// <returns>指定した入力だけを変更したケースです。削除済みの引数は明示的に除去できます。</returns>
    internal CustomNodeTestCase WithInput(string name, string? text)
    {
        Dictionary<string, string> values = new(Inputs, StringComparer.Ordinal);
        if (text is null)
        {
            values.Remove(name);
        }
        else
        {
            values[name] = text;
        }
        return this with { Inputs = values };
    }
}
