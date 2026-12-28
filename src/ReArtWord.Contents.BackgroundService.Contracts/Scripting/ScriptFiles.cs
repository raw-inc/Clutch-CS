namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>解析と実行で同じ仮想ツリーを扱います。Windows で別名になるパスは保存元の OS にかかわらず拒否します。</summary>
public static class ScriptFiles
{
    /// <summary>コード本体に対応する名前です。補助ファイルには使用できません。</summary>
    /// <returns>言語ごとの入口ファイル名です。</returns>
    public static string Entry(string language) => language switch
    {
        "csharp" => "Main.cs",
        "python" => "main.py",
        "javascript" => "main.mjs",
        _ => throw new FormatException("script.languageOrCodeInvalid"),
    };

    /// <summary>一時領域への書き出し前に、参照名の衝突と定義全体のサイズを検査します。</summary>
    /// <returns>有効なファイル集合なら true を返します。</returns>
    public static bool Valid(ScriptAnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Files is null)
        {
            return true;
        }
        bool supported = request.Language is "csharp" or "python" or "javascript";
        if (request.Code is null || !supported
            || request.Continuous || request.SyntaxOnly || 63 < request.Files.Count || 65536 < request.Code.Length)
        {
            return false;
        }
        string entry = Entry(request.Language);
        string extension = Path.GetExtension(entry);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase) { entry };
        int total = request.Code.Length;
        foreach ((string path, string text) in request.Files)
        {
            if (text is null || 65536 < text.Length || 262144 < (total += text.Length) || path.Length == 0 || 128 < path.Length
                || !path.EndsWith(extension, StringComparison.Ordinal) || !names.Add(path))
            {
                return false;
            }
            string[] parts = path[..^extension.Length].Split('/');
            if (8 < parts.Length || parts.Any(part => !ValidPart(part)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>ディレクトリもファイルも拡張子以外のドットや区切り文字を含まない名前に限定します。</summary>
    /// <returns>通常ファイルとして扱える名前です。</returns>
    private static bool ValidPart(string part)
    {
        if (part.Length == 0 || 64 < part.Length || !part.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-'))
        {
            return false;
        }
        string upper = part.ToUpperInvariant();
        return upper is not ("CON" or "PRN" or "AUX" or "NUL" or "NODE_MODULES")
            && !(upper.Length == 4 && upper[..3] is "COM" or "LPT" && char.IsDigit(upper[3]));
    }
}
