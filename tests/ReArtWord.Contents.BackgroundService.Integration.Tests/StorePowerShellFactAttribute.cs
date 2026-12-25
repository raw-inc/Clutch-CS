using System.Security.Principal;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>Store 版の実起動は、試験ユーザーのアプリ実行エイリアスを使える環境でだけ検証します。</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class StorePowerShellFactAttribute : FactAttribute
{
    /// <summary>CI でストアのインストールや権限変更は行いません。</summary>
    public StorePowerShellFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows のアプリ実行エイリアスを使用します。";
            return;
        }
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Skip = "Store 版を登録した通常ユーザーで実行してください。昇格時の拒否は別の試験で確認します。";
        }
        else if (!File.Exists(Alias) || (File.GetAttributes(Alias) & FileAttributes.ReparsePoint) == 0)
        {
            Skip = "試験ユーザーに Store 版 PowerShell のアプリ実行エイリアスがありません。";
        }
    }

    /// <summary>試験を実行する Windows ユーザーの起動口です。</summary>
    internal static string Alias => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "pwsh.exe");
}
