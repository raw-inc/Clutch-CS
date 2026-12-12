using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

/// <summary>Windows が起動してからの経過時間を、スリープ・休止時間を含めて取得します。</summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsUptime
{
    /// <summary>Win32 の入力時刻や同じ PC 内で共有する時刻と比較できるミリ秒値です。</summary>
    public static long Milliseconds => (long)GetTickCount64();

    /// <summary>スリープ中も進む起動時計を読みます。</summary>
    /// <returns>OS 起動からのミリ秒数です。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial ulong GetTickCount64();
}
