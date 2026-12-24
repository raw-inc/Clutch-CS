using System.Text.Json;

namespace ReArtWord.Contents.BackgroundService.CommandLineFixture;

/// <summary>シェルを介さずに端末入出力と起動回数を確認する試験用アプリです。</summary>
internal static class TerminalFixture
{
    /// <summary>一回の起動ごとに記録を残し、指定した入出力を行います。</summary>
    /// <returns>CLI の終了コードと区別するためのアプリ終了値です。</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        string path = Path.Combine(args[1], Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".started");
        await File.WriteAllTextAsync(path, Environment.CurrentDirectory).ConfigureAwait(false);
        switch (args[0])
        {
            case "identity":
                if (OperatingSystem.IsWindows())
                {
                    using System.Security.Principal.WindowsIdentity user = System.Security.Principal.WindowsIdentity.GetCurrent();
                    bool admin = new System.Security.Principal.WindowsPrincipal(user).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                    Console.Write(JsonSerializer.Serialize(new { sid = user.User!.Value, admin, system = user.IsSystem }));
                }
                else
                {
                    Console.Write(JsonSerializer.Serialize(new { user = Environment.UserName }));
                }
                return 0;
            case "vector":
                string[] expected = ["", "展示", "two words", "a\"b", "trailing \\", "--peer", "secret", "--stdin"];
                if (!args.AsSpan(2).SequenceEqual(expected, StringComparer.Ordinal))
                {
                    return 15;
                }
                await Console.Out.WriteAsync("argv-ok").ConfigureAwait(false);
                return 0;
            case "ask":
                await Console.Out.WriteAsync("Save? ").ConfigureAwait(false);
                string? answer = Console.ReadLine();
                Console.WriteLine("final=" + answer);
                return 7;
            case "flood":
                await Console.Out.WriteAsync(new string('o', 524288)).ConfigureAwait(false);
                await Console.Error.WriteAsync(new string('e', 524288)).ConfigureAwait(false);
                return 0;
            case "input":
                string text = await Console.In.ReadToEndAsync().ConfigureAwait(false);
                Console.Write(JsonSerializer.Serialize(new { text, arguments = args[2..] }));
                await Console.Error.WriteAsync("last error").ConfigureAwait(false);
                return 7;
            case "wait":
                string finish = Path.Combine(args[1], "finish");
                while (!File.Exists(finish))
                {
                    await Task.Delay(30).ConfigureAwait(false);
                }
                break;
        }
        await Console.Out.WriteAsync("2.4.0").ConfigureAwait(false);
        return 0;
    }
}
