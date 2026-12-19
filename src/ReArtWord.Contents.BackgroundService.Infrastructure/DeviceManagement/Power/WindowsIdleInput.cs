using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.DeviceManagement.Power;

/// <summary>Session 0ではなく全ログオンセッションの最後の入力を確認します。</summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsIdleInput
{
    /// <summary>一つでも未確認のセッションがあれば、無操作であると推測しません。</summary>
    /// <returns>最も新しいログオン・接続・入力時刻。確認できない場合はnullです。</returns>
    public static DeviceUserActivity? LastActivity(DeviceUserActivity? console = null)
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr sessions, out int count))
        {
            return null;
        }
        try
        {
            if (count < 0 || 1024 < count)
            {
                return null;
            }
            int size = IntPtr.Size == 8 ? 24
                                        : 12;
            int stateOffset = IntPtr.Size == 8 ? 16
                                               : 8;
            DateTimeOffset? latest = null;
            List<string> identities = [], samples = [];
            TimeSpan? shortest = TimeSpan.MaxValue;
            for (int index = 0; index < count; index++)
            {
                IntPtr item = IntPtr.Add(sessions, index * size);
                int id = Marshal.ReadInt32(item);
                int state = Marshal.ReadInt32(item, stateOffset);
                if (id == 0 || state is 6 or 8 or 9)
                {
                    continue;
                }
                (bool valid, DeviceUserActivity? activity) = SessionActivity(id, console);
                if (!valid)
                {
                    return null;
                }
                if (activity is not null)
                {
                    identities.Add(activity.Identity);
                    samples.Add(activity.InputSample ?? activity.Identity);
                    if (activity.IdleFor is not { } idle)
                    {
                        shortest = null;
                    }
                    else if (idle < shortest)
                    {
                        shortest = idle;
                    }
                    if (latest is null || latest < activity.LastActivity)
                    {
                        latest = activity.LastActivity;
                    }
                }
            }
            if (latest is not { } time)
            {
                return null;
            }
            return new(0, time, ContractJson.Hash(identities.Order(StringComparer.Ordinal).ToArray()))
            {
                IdleFor = shortest, InputSample = ContractJson.Hash(samples.Order(StringComparer.Ordinal).ToArray())
            };
        }
        finally
        {
            WTSFreeMemory(sessions);
        }
    }

    /// <summary>AC状態が未確定なら、どちらのタイマーも使いません。</summary>
    /// <returns>商用電源ならtrue、電池ならfalse、未確認ならnullです。</returns>
    internal static bool? OnAcPower()
    {
        byte[] status = new byte[12];
        if (!GetSystemPowerStatus(status))
        {
            return null;
        }
        return status[0] switch { 0 => false, 1 => true, _ => null };
    }

    /// <summary>WTSINFOEX_LEVEL1のFILETIMEを読みます。</summary>
    /// <returns>読取り成否と利用者が存在する場合の最終入力等です。</returns>
    private static (bool Valid, DeviceUserActivity? Activity) SessionActivity(int id, DeviceUserActivity? console)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, id, 25, out IntPtr data, out int bytes))
        {
            return (false, null);
        }
        try
        {
            // WTSINFOEX: DWORD Level + 8-byte aligned union. Level1's strings precede five LARGE_INTEGER times.
            if (bytes < 232 || Marshal.ReadInt32(data) != 1)
            {
                return (false, null);
            }
            string? user = Marshal.PtrToStringUni(IntPtr.Add(data, 86), 21)?.TrimEnd('\0');
            if (string.IsNullOrEmpty(user))
            {
                return (true, null);
            }
            long input = Marshal.ReadInt64(data, 192);
            if (input == 0)
            {
                using Process process = Process.GetCurrentProcess();
                DeviceUserActivity? local = id == process.SessionId ? CurrentSession()
                                                                    : console;
                if (local?.SessionId != id || id != WTSGetActiveConsoleSessionId())
                {
                    return (false, null);
                }
                return (true, local with { Identity = $"{local.Identity}:{Marshal.ReadInt64(data, 168)}" });
            }
            long logon = Marshal.ReadInt64(data, 168), connect = Marshal.ReadInt64(data, 176);
            long activity = Math.Max(input, Math.Max(logon, connect));
            if (input < 0 || logon < 0 || connect < 0)
            {
                return (false, null);
            }

            // WTSは入力日時を返すため、時計補正をまたぐ差分を無操作時間として使いません。
            // 入力・接続・ログオンの組合せが変わらずに経過した時間を監視側で測ります。
            return (true, new(id, DateTimeOffset.FromFileTime(activity), $"wts:{id}:{activity}") { InputSample = $"wts:{id}:{input}:{connect}:{logon}" });
        }
        catch (ArgumentOutOfRangeException)
        {
            return (false, null);
        }
        finally
        {
            WTSFreeMemory(data);
        }
    }

    /// <summary>コンソールでGetLastInputInfoを呼び、tick値を時刻と別の識別子に保持します。</summary>
    /// <returns>同じ入力を別プロセスでも同じ識別子で表す確認結果です。</returns>
    public static DeviceUserActivity? CurrentSession()
    {
        using Process process = Process.GetCurrentProcess();
        if (process.SessionId == 0 || process.SessionId != WTSGetActiveConsoleSessionId())
        {
            return null;
        }
        byte[] data = new byte[8];
        BitConverter.TryWriteBytes(data, 8);
        if (!GetLastInputInfo(data))
        {
            return null;
        }

        // LASTINPUTINFO.dwTime はスリープ中も進む Windows の起動時計の下位32ビットです。
        // .NET 11 以降の Environment.TickCount64 はスリープ時間を含まないため、
        // 両者を引くと復帰直後の入力を約49日前のものと誤認することがあります。
        // https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/11/environment-tickcount-windows-behavior
        return ConsoleActivity(process.SessionId, BitConverter.ToUInt32(data, 4), Processes.WindowsUptime.Milliseconds, DateTimeOffset.UtcNow);
    }

    /// <summary>入力時刻の折り返しを考慮し、起動前に相当する値は採用しません。</summary>
    /// <returns>直近の入力、または判定できない場合は null。</returns>
    internal static DeviceUserActivity? ConsoleActivity(int sessionId, uint input, long uptime, DateTimeOffset now)
    {
        uint elapsed = unchecked((uint)uptime - input);
        long inputTick = uptime - elapsed;
        if (inputTick < 0)
        {
            return null;
        }
        TimeSpan idle = TimeSpan.FromMilliseconds(elapsed);
        return new(sessionId, now - idle, $"console:{sessionId}:{inputTick}") { IdleFor = idle };
    }

    /// <summary>このプロセスの対話セッションの最終入力tickを取得します。</summary>
    /// <returns>確認成否です。</returns>
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo([In, Out] byte[] data);

    /// <summary>接続中のコンソールを取得します。</summary>
    /// <returns>セッション識別子です。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WTSGetActiveConsoleSessionId();

    /// <summary>ログオンセッションを列挙します。</summary>
    /// <returns>列挙成否です。</returns>
    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    /// <summary>指定セッションの拡張情報を取得します。</summary>
    /// <returns>照会成否です。</returns>
    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(IntPtr server, int session, int information, out IntPtr buffer, out int bytes);

    /// <summary>WTS所有の領域を解放します。</summary>
    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void WTSFreeMemory(IntPtr buffer);

    /// <summary>現在の電源供給を読みます。</summary>
    /// <returns>取得成否です。</returns>
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus([Out] byte[] status);
}
