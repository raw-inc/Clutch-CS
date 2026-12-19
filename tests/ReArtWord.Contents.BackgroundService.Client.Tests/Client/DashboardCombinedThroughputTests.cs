using ReArtWord.Contents.BackgroundService.Client.Overview.Hosts;
using ReArtWord.Contents.BackgroundService.Client.Overview.Telemetry;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>双方向の合計を数値・グラフ・目盛りで共有し、欠測や単位を維持することを検証します。</summary>
public sealed class DashboardCombinedThroughputTests
{
    /// <summary>転送量や境界値では警告せず、代表GPUの使用率とVRAMの比率を区別します。</summary>
    [Fact]
    public void OnlyUsageOverThresholdAppearsInHostAlert()
    {
        ResourceSample transfer = Sample(1048576, 2097152);
        ResourceSample sample = transfer with
        {
            Metrics =
            [
                .. transfer.Metrics,
                new("cpu.usage", "machine", 80, "%"),
                new("memory.usage", "machine", 81, "%"),
                new("network.sent.rate", "machine", 125000, "bytes/s"),
                new("gpu.memory.total", "small", 100, "bytes"),
                new("gpu.usage", "small", 95, "%"),
                new("gpu.memory.total", "large", 200, "bytes"),
                new("gpu.memory.used", "large", 180, "bytes"),
                new("gpu.usage", "large", 85, "%")
            ]
        };

        Assert.Empty(DashboardMetrics.HighUsage(transfer));
        Assert.Equal(3, DashboardMetrics.AboveThreshold(sample));
        Assert.Equal([("MEM", 81d), ("GPU", 85d), ("VRAM", 90d)], DashboardMetrics.HighUsage(sample));
    }

    /// <summary>IOの合計値をそのままグラフと上限へ使い、方向別の値も保持します。</summary>
    [Fact]
    public void DiskTotalDrivesNumberTrendAndScale()
    {
        ResourceSample first = Sample(1048576, 3 * 1048576);
        ResourceSample last = first with { Id = Guid.NewGuid(), ObservedAt = first.ObservedAt.AddSeconds(3), Metrics = Sample(2 * 1048576, 1048576d).Metrics };
        Assert.Equal(3 * 1048576, DashboardMetrics.Value(last, "disk.transfer.rate"));
        Assert.Equal(2 * 1048576, DashboardMetrics.Value(last, "disk.read.rate"));
        Assert.Equal(1048576, DashboardMetrics.Value(last, "disk.write.rate"));
        double maximum = DashboardMetrics.ThroughputMaximum([first, last], "disk.transfer.rate", 1048576d);
        Assert.Equal(4 * 1048576, maximum);
        Assert.Equal("M297.000,0.00 L300.000,25.00 ", DashboardMetrics.Trend([first, last], "disk.transfer.rate", "machine", maximum));
    }

    /// <summary>NWの合計も同一サンプルのbytes/sから作り、Kbps/Mbpsの表示選択はグラフ値を変えません。</summary>
    [Fact]
    public void NetworkTotalUsesBothDirectionsWithStableByteScale()
    {
        using ClientCultureScope culture = new("en-US");
        ResourceSample first = Sample(0, 0d) with { Metrics = [new("network.received.rate", "machine", 50000d, "bytes/s"), new("network.sent.rate", "machine", 100000d, "bytes/s")] };
        ResourceSample last = first with { Id = Guid.NewGuid(), ObservedAt = first.ObservedAt.AddSeconds(3), Metrics = [new("network.received.rate", "machine", 90000d, "bytes/s"), new("network.sent.rate", "machine", 210000d, "bytes/s")] };
        Assert.Equal(150000, DashboardMetrics.Value(first, "network.transfer.rate"));
        Assert.Equal(("1.20", "Mbps"), OverviewHostCard.NetworkThroughput(DashboardMetrics.Value(first, "network.transfer.rate")));
        double maximum = DashboardMetrics.ThroughputMaximum([first, last], "network.transfer.rate", 125d);
        Assert.Equal(375000, maximum);
        Assert.Equal("M297.000,60.00 L300.000,20.00 ", DashboardMetrics.Trend([first, last], "network.transfer.rate", "machine", maximum));
    }

    /// <summary>80%を超えた部分だけを補間し、欠測区間や転送速度には強調線を描きません。</summary>
    [Theory]
    [InlineData("cpu.usage", true)]
    [InlineData("memory.usage", true)]
    [InlineData("gpu.usage", true)]
    [InlineData("gpu.memory.usage", true)]
    [InlineData("disk.transfer.rate", false)]
    [InlineData("network.transfer.rate", false)]
    public void HighlightFollowsUsageCrossings(string metric, bool isUsage)
    {
        ResourceSample first = Sample(0, 0);
        ResourceSample At(int seconds, double value) => first with
        {
            ObservedAt = first.ObservedAt.AddSeconds(seconds),
            Metrics = [new(metric, "machine", value, "percent")]
        };
        ResourceSample[] samples = [At(0, 70), At(4, 90), At(8, 70), At(12, 80), At(16, 80), At(40, 99)];
        string highlight = DashboardMetrics.TrendPaths(samples, metric, "machine", 100).Highlight;
        Assert.Equal(isUsage ? "M262.000,20.00 L264.000,10.00 M264.000,10.00 L266.000,20.00 "
                             : string.Empty, highlight);
    }

    /// <summary>片側欠測・負値・非有限値や加算時のオーバーフローを部分合計で代替しません。</summary>
    [Theory]
    [InlineData(null, 1d)]
    [InlineData(1d, null)]
    [InlineData(-1d, 2d)]
    [InlineData(2d, -1d)]
    [InlineData(double.NaN, 2d)]
    [InlineData(2d, double.PositiveInfinity)]
    [InlineData(double.MaxValue, double.MaxValue)]
    public void IncompleteTotalsStayUnknown(double? read, double? write)
    {
        Assert.Null(DashboardMetrics.Value(Sample(read, write), "disk.transfer.rate"));
    }

    /// <summary>別時刻・別対象の値を補完に使わず、欠測の前後を接続しません。</summary>
    [Fact]
    public void PartialSamplesBreakCombinedTrend()
    {
        ResourceSample first = Sample(1, 2d);
        ResourceSample missing = first with { Id = Guid.NewGuid(), ObservedAt = first.ObservedAt.AddSeconds(3), Metrics = [new("disk.read.rate", "machine", 4d, "bytes/s"), new("disk.write.rate", "another", 5d, "bytes/s")] };
        ResourceSample last = first with { Id = Guid.NewGuid(), ObservedAt = first.ObservedAt.AddSeconds(6) };
        Assert.Null(DashboardMetrics.Value(missing, "disk.transfer.rate"));
        Assert.DoesNotContain("L", DashboardMetrics.Trend([first, missing, last], "disk.transfer.rate", "machine", 10d), StringComparison.Ordinal);
        Assert.Equal(0, DashboardMetrics.Value(Sample(0, 0d), "disk.transfer.rate"));
    }

    /// <summary>十進のbit/sで単位を切り替え、数値は指定した地域設定で表示します。</summary>
    [Theory]
    [InlineData("en-US", 0d, "0.00", "Kbps")]
    [InlineData("en-US", 125d, "1.00", "Kbps")]
    [InlineData("en-US", 12500d, "100.00", "Kbps")]
    [InlineData("en-US", 124999d, "999.99", "Kbps")]
    [InlineData("en-US", 125000d, "1.00", "Mbps")]
    [InlineData("en-US", 12500000d, "100.00", "Mbps")]
    [InlineData("en-US", null, "—", "Mbps")]
    [InlineData("en-US", -1d, "—", "Mbps")]
    [InlineData("en-US", double.NaN, "—", "Mbps")]
    [InlineData("fr-FR", 12500d, "100,00", "Kbps")]
    [InlineData("fr-FR", 125000d, "1,00", "Mbps")]
    [InlineData("fr-FR", null, "—", "Mbps")]
    [InlineData("ja-JP", 125000d, "1.00", "Mbps")]
    public void NetworkValuesUseDecimalAdaptiveUnits(string cultureName, double? bytes, string number, string unit)
    {
        using ClientCultureScope culture = new(cultureName);
        Assert.Equal((number, unit), OverviewHostCard.NetworkThroughput(bytes));
    }

    /// <summary>同じホスト・時刻のディスク観測を作ります。</summary>
    /// <returns>方向別の取得状態を持つサンプルです。</returns>
    private static ResourceSample Sample(double? read, double? write) => new(Guid.NewGuid(), "peer", DateTimeOffset.UtcNow,
        [new("disk.read.rate", "machine", read, "bytes/s"), new("disk.write.rate", "machine", write, "bytes/s")], InstanceId: Guid.NewGuid());
}
