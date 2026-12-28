using System.Globalization;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Nodes.Scripting.Debugging;

/// <summary>試験用の一時領域だけで停止と再開を受け渡します。外部から接続できるデバッグポートは開きません。</summary>
internal sealed class ScriptPauseChannel(IReadOnlyList<string> breakpoints)
{
    private string? directory;
    private int resumed;

    /// <summary>子プロセスが読む停止条件を起動前に固定します。</summary>
    /// <returns>条件の書き込み完了です。</returns>
    internal async Task PrepareAsync(string root, CancellationToken cancellationToken = default)
    {
        await File.WriteAllBytesAsync(Path.Combine(root, "breakpoints.json"), JsonSerializer.SerializeToUtf8Bytes(breakpoints, ContractJson.Options), cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref directory, root);
    }

    /// <summary>子が一時ファイルから公開済みの情報だけを読みます。再開を送った直後の古い位置は表示しません。</summary>
    /// <returns>現在の停止位置、実行中なら null です。</returns>
    internal ScriptPause? Read()
    {
        string? root = Volatile.Read(ref directory);
        if (root is null)
        {
            return null;
        }
        string path = Path.Combine(root, "pause.json");
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (131072 < input.Length)
            {
                throw new InvalidDataException("script.debug.outputLimit");
            }
            ScriptPause? pause = JsonSerializer.Deserialize<ScriptPause>(input, ContractJson.Options);
            if (pause is { File: not null, Variables: not null, Stack: not null } && 0 < pause.Line && resumed < pause.Sequence)
            {
                return pause;
            }
        }
        catch (IOException)
        {
            // 停止の解除や子プロセスの終了と重なったときは次の照会で状態を確認します。
        }
        return null;
    }

    /// <summary>同じ操作の遅延や重複で、次の停止位置まで飛ばさないようにします。</summary>
    /// <returns>指定した停止回に再開を通知できたかです。</returns>
    internal bool Resume(int sequence, bool step)
    {
        if (Read()?.Sequence != sequence)
        {
            return false;
        }
        string action = step ? "step"
                             : "continue";
        string path = Path.Combine(directory!, action + "-" + sequence.ToString(CultureInfo.InvariantCulture));
        using FileStream signal = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        resumed = sequence;
        return true;
    }
}
