using ReArtWord.Contents.BackgroundService.Contracts.Desktop;

namespace ReArtWord.Contents.BackgroundService.CoreService.Desktop.Video;

/// <summary>要求された設定を扱える候補を順に試し、実際に符号化できた方式を選びます。</summary>
internal static class DesktopEncoderSelection
{
    private static readonly TimeSpan probeLimit = TimeSpan.FromSeconds(5);

    /// <summary>通常の確認で使い切らなかった時間を、ほかに選択肢がない最後の候補だけに回します。</summary>
    /// <returns>取得方式とエンコーダーの組み合わせです。</returns>
    internal static async Task<DesktopEncoding> SelectAsync(EDesktopVideoCodec codec, DesktopVideoSettings? settings, bool duplicationAvailable, bool pacingAvailable,
        Func<DesktopEncoding, TimeSpan, CancellationToken, Task<int?>> probe, TimeProvider clock, CancellationToken cancellationToken = default){
        string[] names = DesktopEncoder.CandidatesFor(codec, settings).ToArray();
        bool[] captures = duplicationAvailable ? [true, false]
                                               : [false];
        TimeSpan unused = TimeSpan.Zero;
        foreach (string name in names)
        {
            foreach (bool duplication in captures)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DesktopEncoding selected = new(name, duplication, codec);
                bool last = !duplication && string.Equals(name, names[^1], StringComparison.Ordinal);
                TimeSpan limit = last ? probeLimit + unused
                                      : probeLimit;
                long started = clock.GetTimestamp();
                int? exitCode = await probe(selected, limit, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (exitCode == 0)
                {
                    if (duplication && pacingAvailable && 30 < settings?.FramesPerSecond)
                    {
                        // 高頻度の取得に対応しない FFmpeg でも、確認済みの標準取得を使えます。
                        DesktopEncoding paced = selected with { Paced = true };
                        int? pacedExit = await probe(paced, probeLimit, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (pacedExit == 0)
                        {
                            return paced;
                        }
                    }
                    return selected;
                }
                if (last)
                {
                    if (exitCode is null)
                    {
                        throw new TimeoutException("The final desktop encoder probe timed out.");
                    }
                    throw new IOException("The final desktop encoder probe failed.", exitCode.Value);
                }

                // 対応しない GPU はすぐ判明しても、CPU での最初の 1 枚には時間がかかることがあります。
                // 前段の応答が遅くても後続の試行枠は削らず、繰り越しは最大 1 回分に限ります。
                TimeSpan elapsed = clock.GetElapsedTime(started);
                if (exitCode is not null && elapsed < probeLimit)
                {
                    unused += probeLimit - elapsed;
                    if (probeLimit < unused)
                    {
                        unused = probeLimit;
                    }
                }
            }
        }
        throw new InvalidOperationException("No desktop encoder supports the requested settings.");
    }
}
