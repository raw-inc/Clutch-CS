using Xunit;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>Linux 専用のデータ駆動試験を他の OS では理由付きで除外します。</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class LinuxTheoryAttribute : TheoryAttribute
{
    /// <summary>Linux 以外で未実施の試験を成功として報告しません。</summary>
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux 専用の試験です。";
        }
    }
}
