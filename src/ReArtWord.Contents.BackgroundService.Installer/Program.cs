using Avalonia;

namespace ReArtWord.Contents.BackgroundService.Installer;

/// <summary>管理者権限を要求しない対話画面の入口です。</summary>
internal static class Program
{
    /// <summary>必要な配置操作のときだけ別helperを昇格します。</summary>
    [STAThread]
    private static void Main(string[] args) => AppBuilder.Configure<InstallerApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
