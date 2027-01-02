using ReArtWord.Contents.BackgroundService.Contracts.Desktop;
using ReArtWord.Contents.BackgroundService.CoreService.Desktop.Video;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Resources;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Management;

/// <summary>応答の遅い取得方式があっても、指定した設定のまま最後の候補まで試します。</summary>
public sealed class DesktopEncoderSelectionTests
{
    private static readonly TimeSpan slice = TimeSpan.FromSeconds(5);
    private static readonly DesktopVideoSettings detailed = new(120, 12000, CodecDetails: new(12, null, 2, 23));

    /// <summary>GPU の非対応を早く検出できた場合だけ、最後のソフトウェア符号化に残り時間を回します。</summary>
    /// <returns>候補の順序、取得方式、時間の上限、選択したコーデックの確認です。</returns>
    [Theory]
    [InlineData(EDesktopVideoCodec.H264, "h264_nvenc", "libx264")]
    [InlineData(EDesktopVideoCodec.H265, "hevc_nvenc", "libx265")]
    [InlineData(EDesktopVideoCodec.Vp9, "vp9_qsv", "libvpx-vp9")]
    public async Task OnlyTheLastCandidateUsesUnspentTimeAsync(EDesktopVideoCodec codec, string hardware, string software)
    {
        ResourceSelectionClock clock = new();
        List<DesktopEncoding> calls = [];
        DesktopVideoSettings settings = codec == EDesktopVideoCodec.Vp9 ? DesktopVideoSettings.FromWire(0, true)
                                                                        : detailed;
        DesktopEncoding result = await DesktopEncoderSelection.SelectAsync(codec, settings, true, true, ProbeAsync, clock);
        Assert.Equal(new DesktopEncoding(software, false, codec), result);
        DesktopEncoding[] expected = [new(hardware, true, codec), new(hardware, false, codec), new(software, true, codec), result];
        Assert.Equal(expected, calls);
        Assert.True(clock.GetElapsedTime(0) <= slice * calls.Count);

        Task<int?> ProbeAsync(DesktopEncoding candidate, TimeSpan limit, CancellationToken cancellationToken)
        {
            calls.Add(candidate);
            clock.Adjust(TimeSpan.FromHours(-2));
            if (calls.Count <= 2)
            {
                Assert.Equal(slice, limit);
                clock.Advance(TimeSpan.FromSeconds(3.5));
                return Task.FromResult<int?>(-1);
            }
            if (candidate.Duplication)
            {
                Assert.Equal(slice, limit);
                clock.Advance(limit);
                return Task.FromResult<int?>(null);
            }
            Assert.Equal(TimeSpan.FromSeconds(8), limit);
            clock.Advance(TimeSpan.FromSeconds(6.5));
            return Task.FromResult<int?>(0);
        }
    }

    /// <summary>取得方式が一つの場合にも、使っていない候補の時間を加算しません。</summary>
    /// <returns>全試行が時間切れになった場合と、最終候補からエラーが返った場合を区別します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureRetainsTheLastProbeResultAsync(bool timeout)
    {
        ResourceSelectionClock clock = new();
        int count = 0;
        Task<DesktopEncoding> select = DesktopEncoderSelection.SelectAsync(EDesktopVideoCodec.H265, detailed, false, true, ProbeAsync, clock);
        if (timeout)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => select);
        }
        else
        {
            IOException error = await Assert.ThrowsAsync<IOException>(() => select);
            Assert.Equal(-22, error.HResult);
        }
        Assert.Equal(2, count);

        Task<int?> ProbeAsync(DesktopEncoding candidate, TimeSpan limit, CancellationToken cancellationToken)
        {
            count++;
            Assert.False(candidate.Duplication);
            Assert.Equal(!timeout && count == 2 ? slice * 2
                                                : slice, limit);
            if (timeout)
            {
                clock.Advance(limit);
                return Task.FromResult<int?>(null);
            }
            return Task.FromResult<int?>(-22);
        }
    }

    /// <summary>高頻度取得の確認は標準取得とは別です。失敗しても別のエンコーダーへ切り替えません。</summary>
    /// <returns>追加確認だけが時間切れになっても、先に動作した取得方式を選ぶことです。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PacingUsesItsOwnLimitAndRetainsStandardCaptureAsync(bool supported)
    {
        int count = 0;
        DesktopEncoding chosen = await DesktopEncoderSelection.SelectAsync(EDesktopVideoCodec.H265, detailed, true, true, ProbeAsync, new ResourceSelectionClock());
        Assert.Equal(4, count);
        Assert.Equal(new DesktopEncoding("libx265", true, EDesktopVideoCodec.H265, supported), chosen);

        Task<int?> ProbeAsync(DesktopEncoding candidate, TimeSpan limit, CancellationToken cancellationToken)
        {
            count++;
            Assert.Equal(slice, limit);
            if (count <= 2)
            {
                return Task.FromResult<int?>(-1);
            }
            Assert.Equal(count == 4, candidate.Paced);
            return Task.FromResult<int?>(candidate.Paced && !supported ? null
                                                                       : 0);
        }
    }

    /// <summary>セッションが取り消されたら、成功と同時であっても映像を開始しません。</summary>
    /// <returns>後続の候補を試さずに元の取消を呼び出し側へ通知します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationWinsOverTheProbeResultAsync(bool success)
    {
        using CancellationTokenSource stop = new();
        int count = 0;
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DesktopEncoderSelection.SelectAsync(EDesktopVideoCodec.H265, detailed, true, true, ProbeAsync, new ResourceSelectionClock(), stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(1, count);

        async Task<int?> ProbeAsync(DesktopEncoding candidate, TimeSpan limit, CancellationToken cancellationToken)
        {
            count++;
            Assert.Equal(stop.Token, cancellationToken);
            await stop.CancelAsync().ConfigureAwait(false);
            return success ? 0
                           : -1;
        }
    }
}
