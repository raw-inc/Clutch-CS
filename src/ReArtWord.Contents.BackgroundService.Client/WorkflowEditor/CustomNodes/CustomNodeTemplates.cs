using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;

namespace ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.CustomNodes;

/// <summary>ネットワークやファイルへの副作用を持たない入口と補助ファイルを用意します。</summary>
internal static class CustomNodeTemplates
{
    /// <summary>作成直後から複数ファイルの解析と単体実行を試せます。</summary>
    /// <returns>まだ配布しないコード定義です。</returns>
    internal static WorkflowDefinition Create(string name, string category, string language)
    {
        (string entry, string file, string helper) = language switch
        {
            "csharp" => (
                """
                public static double Run(double value, double scale = 1.0)
                {
                    double result = Scale.Apply(value, scale);
                    return result;
                }
                """,
                "Logic/Scale.cs",
                """
                internal static class Scale
                {
                    public static double Apply(double value, double scale)
                    {
                        return value * scale;
                    }
                }
                """),
            "python" => (
                """
                from .logic.scale import apply

                def run(value: float, scale: float = 1.0) -> float:
                    result = apply(value, scale)
                    return result
                """,
                "logic/scale.py",
                """
                def apply(value, scale):
                    return value * scale
                """),
            "javascript" => (
                """
                import { apply } from './logic/scale.mjs';

                /**
                 * @param {number} value
                 * @param {number} scale
                 * @returns {number}
                 */
                export function run(value, scale = 1.0) {
                    const result = apply(value, scale);
                    return result;
                }
                """,
                "logic/scale.mjs",
                """
                export function apply(value, scale) {
                    return value * scale;
                }
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(language)),
        };
        ScriptAnalysisRequest request = new(language, entry, Files: new Dictionary<string, string>(StringComparer.Ordinal) { [file] = helper });
        return new CustomNodeProject(request, category.Trim(), []).Document("custom-" + Guid.NewGuid().ToString("N"), name.Trim());
    }

    /// <summary>設定上の言語識別子を画面での呼称に変換します。</summary>
    /// <returns>言語の正式表記です。</returns>
    internal static string LanguageName(string language) => language switch
    {
        "csharp" => "C#",
        "python" => "Python",
        "javascript" => "JavaScript",
        _ => language,
    };
}
