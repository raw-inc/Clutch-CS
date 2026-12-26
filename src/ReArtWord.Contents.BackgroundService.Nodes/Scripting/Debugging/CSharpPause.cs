using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Nodes.Scripting.Debugging;

/// <summary>試験用の子プロセス内でのみ有効です。停止回を直列化し、別スレッドへの再開指示の取り違えを防ぎます。</summary>
internal sealed class CSharpPause(string directory, HashSet<string> points)
{
    private readonly Lock gate = new();
    private bool stepping = points.Count == 0;
    private int sequence;

    /// <summary>実行ごとの一時領域から停止点を読み込みます。</summary>
    internal static void Install(string root)
    {
        string[] locations = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(root, "breakpoints.json"))) ?? [];
        CSharpPause session = new(root, new(locations, StringComparer.Ordinal));
        AppContext.SetData("Clutch.Debug", (Action<string, int, string[], object?[]>)session.Hit);
    }

    /// <summary>子プロセスだけを待機させます。取消・切断・期限切れ時は親のプロセス管理が終了させます。</summary>
    private void Hit(string path, int line, string[] names, object?[] values)
    {
        using (gate.EnterScope())
        {
            string location = path + ":" + line.ToString(CultureInfo.InvariantCulture);
            if (!stepping && !points.Contains(location))
            {
                return;
            }
            Dictionary<string, string> variables = new(StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                // object 型の引数には利用者の型も渡せます。表示だけで ToString の副作用を起こさないようにします。
                string formatted = values[i] switch
                {
                    null => "null",
                    bool or byte or sbyte or char or short or ushort or int or uint or long or ulong or float or double or decimal or string =>
                        Convert.ToString(values[i], CultureInfo.InvariantCulture) ?? "null",
                    _ => "…",
                };

                variables[names[i]] = formatted.Length <= 256 ? formatted
                                                              : formatted[..256] + "…";
            }
            StackFrame[] frames = new StackTrace(true).GetFrames();
            Assembly? assembly = frames.FirstOrDefault(frame => frame.GetFileName() is not null && frame.GetMethod()?.DeclaringType?.Assembly != typeof(CSharpPause).Assembly)?.GetMethod()?.DeclaringType?.Assembly;
            string[] stack = frames.Where(frame => frame.GetMethod()?.DeclaringType?.Assembly == assembly && frame.GetFileName() is not null).Take(16)
                .Select(frame => string.Create(CultureInfo.InvariantCulture, $"{frame.GetMethod()?.Name} · {frame.GetFileName()}:{frame.GetFileLineNumber()}")).ToArray();
            ScriptPause pause = new(++sequence, path, line, variables, stack);
            string temporary = Path.Combine(directory, "pause.tmp");
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(pause, ContractJson.Options));
            File.Move(temporary, Path.Combine(directory, "pause.json"), true);
            string next = Path.Combine(directory, "step-" + sequence.ToString(CultureInfo.InvariantCulture));
            string resume = Path.Combine(directory, "continue-" + sequence.ToString(CultureInfo.InvariantCulture));
            while (!File.Exists(next) && !File.Exists(resume))
            {
                Thread.Sleep(25);
            }
            stepping = File.Exists(next);
            File.Delete(stepping ? next
                                 : resume);
        }
    }
}
