using System.Diagnostics;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Processes;

/// <summary>OS の起動回と開始 tick を使い、観測元が異なる実体を照合します。</summary>
public sealed class LinuxProcessIdentityTests
{
    /// <summary>空白や閉じ括弧を含む comm にも影響されず第22フィールドを読みます。</summary>
    [Fact]
    public void KernelStartIsIndependentOfTheCommandNameAndWallClock()
    {
        Guid boot = Guid.NewGuid();
        string stat = "72 (name ) with ) spaces) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 4294967300 20";
        LinuxProcessStart start = ProcessIdentityReader.ParseLinuxStart(stat, 72, boot);
        Assert.Equal(new LinuxProcessStart(boot, 4294967300), start);
        Assert.Throws<FormatException>(() => ProcessIdentityReader.ParseLinuxStart(stat, 73, boot));
        Assert.Throws<FormatException>(() => ProcessIdentityReader.ParseLinuxStart("72 (short) Z 1", 72, boot));
        Assert.Throws<FormatException>(() => ProcessIdentityReader.ParseLinuxStart(stat, 72, Guid.Empty));
        ProcessIdentity original = new(72, DateTimeOffset.UtcNow) { LinuxStart = start };
        ProcessIdentity observed = original with { StartedAt = original.StartedAt.AddHours(-1) };
        Assert.Equal(original, observed);
        Assert.Equal(original.GetHashCode(), observed.GetHashCode());
        Assert.NotEqual(original, original with { LinuxStart = start with { BootId = Guid.NewGuid() } });
        Assert.NotEqual(original, original with { LinuxStart = start with { StartTicks = start.StartTicks + 1 } });
        Assert.NotEqual(original, original with { ProcessId = 73 });
        Assert.Equal(original, ContractJson.Copy(original));
    }

    /// <summary>従来の記録を読み直しても検証用のハッシュや送信項目を変えません。</summary>
    [Fact]
    public void LegacyRecordsKeepTheirOriginalFingerprint()
    {
        var old = new { processId = Environment.ProcessId, startedAt = DateTimeOffset.UtcNow };
        ProcessIdentity value = JsonSerializer.Deserialize<ProcessIdentity>(JsonSerializer.Serialize(old, ContractJson.Options), ContractJson.Options)!;
        Assert.Null(value.LinuxStart);
        Assert.Equal(ContractJson.Hash(old), ContractJson.Hash(value));
        Assert.NotEqual(value, value with { StartedAt = old.startedAt.AddTicks(1) });
        Assert.NotEqual(value, value with { LinuxStart = new(Guid.NewGuid(), 1) });
    }

    /// <summary>この PC の起動回を照合できない応答は導入の完了や停止の根拠にしません。</summary>
    [Fact]
    public void CurrentInstanceRequiresMatchingKernelEvidence()
    {
        using Process self = Process.GetCurrentProcess();
        ProcessIdentity actual = ProcessIdentityReader.Capture(self);
        if (!OperatingSystem.IsLinux())
        {
            Assert.Null(actual.LinuxStart);
            return;
        }
        LinuxProcessStart start = Assert.IsType<LinuxProcessStart>(actual.LinuxStart);
        string executable = self.MainModule!.FileName;
        Assert.True(InstallationLaunchIdentity.Matches(actual, executable, actual, null));
        ProcessIdentity legacy = actual with { LinuxStart = null };
        Assert.Null(ProcessOs.IsRunning(legacy));
        foreach (ProcessIdentity stale in new[] { legacy, actual with { LinuxStart = start with { BootId = Guid.NewGuid() } },
            actual with { LinuxStart = start with { StartTicks = start.StartTicks + 1 } } })
        {
            Assert.False(InstallationLaunchIdentity.Matches(stale, executable, stale, null));
            using Process? held = ProcessOs.Open(stale);
            Assert.Null(held);
        }
    }
}
