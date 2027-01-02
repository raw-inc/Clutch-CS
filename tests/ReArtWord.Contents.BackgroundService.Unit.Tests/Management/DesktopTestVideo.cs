using System.Diagnostics;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Management;

/// <summary>デスクトップの取得を試験映像に差し替え、検証対象の符号化設定やフィルターを引き継ぎます。</summary>
internal static class DesktopTestVideo
{
    /// <summary>製品と同じ符号化設定で、指定した映像をファイルに保存します。</summary>
    internal static void Encode(ProcessStartInfo start, string source, params string[] output)
    {
        string[] original = start.ArgumentList.ToArray();
        int first = Array.IndexOf(original, "-an"), end = Array.IndexOf(original, "-flush_packets");
        Assert.True(0 <= first && first < end);
        ReplaceArguments(start, ["-f", "lavfi", "-i", source, .. original[first..end], .. output]);
    }

    /// <summary>製品のフィルターを通した各フレームのハッシュを標準出力に送ります。</summary>
    internal static void HashFilteredFrames(ProcessStartInfo start, string source)
    {
        int index = start.ArgumentList.IndexOf("-vf");
        Assert.InRange(index, 0, start.ArgumentList.Count - 2);
        string filter = start.ArgumentList[index + 1];
        ReplaceArguments(start, ["-f", "lavfi", "-i", source, "-vf", filter, "-fps_mode", "vfr", "-f", "framemd5", "-"]);
    }

    /// <summary>保存したファイルを復号し、各フレームのハッシュを標準出力に送ります。</summary>
    internal static void HashDecodedFrames(ProcessStartInfo start, string path)
        => ReplaceArguments(start, ["-i", path, "-f", "framemd5", "-"]);

    /// <summary>入力と出力を入れ替えるときも、FFmpeg の共通オプションを必ず指定します。</summary>
    private static void ReplaceArguments(ProcessStartInfo start, ReadOnlySpan<string> arguments)
    {
        start.ArgumentList.Clear();

        // FFmpeg は映像をファイルやフィルターから読み込む場合も、既定で端末からのキー入力を受け付けます。
        // Linux で試験をバックグラウンドに回すと、端末属性の変更時に SIGTTOU でテストホストごと停止します。
        // 画面取得用の引数を捨てた後も、すべての試験映像で対話入力を無効にします。
        // https://ffmpeg.org/ffmpeg.html#Main-options
        // https://man7.org/linux/man-pages/man3/tcsetattr.3p.html
        start.ArgumentList.Add("-nostdin");
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add("-loglevel");
        start.ArgumentList.Add("error");
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
    }
}
