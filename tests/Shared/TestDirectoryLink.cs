using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Runtime.Processes;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>別の配置を参照するリンクを試験用に作成します。</summary>
internal static class TestDirectoryLink
{
    /// <summary>Windows では昇格が不要なジャンクションを、ほかの OS ではシンボリックリンクを作成します。</summary>
    /// <returns>リンクの作成が完了するまでの処理です。</returns>
    internal static async Task CreateAsync(string path, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            ProcessStartInfo start = new("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            start.ArgumentList.Add("/d");
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(path);
            start.ArgumentList.Add(target);
            using Process process = Process.Start(start) ?? throw new IOException("junction作成を開始できません。");
            await ProcessCompletion.WaitAsync(process).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new IOException("junctionを作成できません。");
            }
        }
        else
        {
            Directory.CreateSymbolicLink(path, target);
        }
    }
}
