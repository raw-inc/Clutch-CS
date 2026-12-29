using Xunit;

namespace ReArtWord.Contents.BackgroundService.Installer.Tests;

/// <summary>Linux 配布一式と試験専用のホームを指定した場合だけ実プロセスを起動します。</summary>
internal sealed class LinuxPackageFactAttribute : FactAttribute
{
    /// <summary>通常のテストから実環境への導入を防ぎます。</summary>
    public LinuxPackageFactAttribute()
    {
        string? home = Environment.GetEnvironmentVariable("CLUTCH_TEST_LINUX_HOME");
        string? package = Environment.GetEnvironmentVariable("CLUTCH_TEST_LINUX_PACKAGE");
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(package) || string.IsNullOrEmpty(home))
        {
            Skip = "Set CLUTCH_TEST_LINUX_PACKAGE and CLUTCH_TEST_LINUX_HOME in an isolated Linux user environment.";
        }
    }
}
