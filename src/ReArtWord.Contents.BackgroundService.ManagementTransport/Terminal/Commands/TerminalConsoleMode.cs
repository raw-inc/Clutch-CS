using System.Runtime.InteropServices;
using System.Text;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>対話中だけ Ctrl+C を入力として扱い、Windows の制御シーケンス表示を有効にします。</summary>
internal sealed partial class TerminalConsoleMode : IDisposable
{
    private readonly bool? previous;
    private readonly uint original;
    private readonly IntPtr handle;

    /// <summary>リダイレクト先のモードには触れません。</summary>
    internal TerminalConsoleMode(bool interactive)
    {
        if (interactive && !Console.IsInputRedirected)
        {
            previous = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
        }
        if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected)
        {
            IntPtr output = GetStdHandle(-11);
            if (GetConsoleMode(output, out original) && SetConsoleMode(output, original | 4))
            {
                handle = output;
            }
        }
    }

    /// <summary>ナビゲーションキーと貼り付けた文字を端末用のバイト列にします。</summary>
    /// <returns>接続先へ送る入力です。</returns>
    internal static byte[] Encode(ConsoleKeyInfo key)
    {
        string value = key.Key switch
        {
            ConsoleKey.UpArrow => "\u001b[A",
            ConsoleKey.DownArrow => "\u001b[B",
            ConsoleKey.RightArrow => "\u001b[C",
            ConsoleKey.LeftArrow => "\u001b[D",
            ConsoleKey.Home => "\u001b[H",
            ConsoleKey.End => "\u001b[F",
            ConsoleKey.Delete => "\u001b[3~",
            ConsoleKey.PageUp => "\u001b[5~",
            ConsoleKey.PageDown => "\u001b[6~",
            ConsoleKey.Backspace => "\u007f",
            ConsoleKey.Tab when key.Modifiers.HasFlag(ConsoleModifiers.Shift) => "\u001b[Z",
            _ when key.KeyChar == 0 => "",
            _ => key.KeyChar.ToString(),
        };
        if (key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.KeyChar != 0)
        {
            value = "\u001b" + value;
        }
        return Encoding.UTF8.GetBytes(value);
    }

    /// <summary>例外、所有者交代、正常終了のどの場合も元の設定に戻します。</summary>
    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            _ = SetConsoleMode(handle, original);
        }
        if (previous.HasValue)
        {
            Console.TreatControlCAsInput = previous.Value;
        }
    }

    /// <summary>コンソールの出力ハンドルを借用します。</summary>
    /// <returns>既存ハンドルです。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetStdHandle(int which);

    /// <summary>既存の表示モードを読みます。</summary>
    /// <returns>取得の成否です。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(IntPtr handle, out uint mode);

    /// <summary>表示モードを変更します。</summary>
    /// <returns>変更の成否です。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(IntPtr handle, uint mode);
}
