using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Runtime.Processes;

/// <summary>この PC の実プロセスと、Core の稼働応答で同じ識別情報を扱います。</summary>
public static class ProcessIdentityReader
{
    private static readonly Lazy<Guid> boot = new(() => Guid.Parse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()));

    /// <summary>Linux カーネルが発行した OS 起動 ID です。</summary>
    public static Guid LinuxBootId => boot.Value;

    /// <summary>実体を確認できない場合は、PID や日時だけで代用しません。</summary>
    /// <returns>保存先とプロセスをまたいで比較する実体です。</returns>
    // OS の開始時刻は表示と時系列のため UTC に揃えます。
    public static ProcessIdentity Capture(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ProcessIdentity identity = new(process.Id, new DateTimeOffset(process.StartTime.ToUniversalTime()));
        if (!OperatingSystem.IsLinux())
        {
            return identity;
        }
        Exception failure;
        try
        {
            string path = "/proc/" + process.Id.ToString(CultureInfo.InvariantCulture) + "/stat";
            LinuxProcessStart start = ParseLinuxStart(File.ReadAllText(path), process.Id, LinuxBootId);
            return identity with { LinuxStart = start };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            failure = error;
        }
        throw new InvalidOperationException("Linux のプロセス識別情報を取得できません。", failure);
    }

    /// <summary>プロセス名には空白や閉じ括弧も使えるため、最後の閉じ括弧の後を第3フィールドとして数えます。</summary>
    /// <returns>同一ブート内の開始 tick を含む識別値です。</returns>
    internal static LinuxProcessStart ParseLinuxStart(string stat, int pid, Guid bootId)
    {
        int end = stat.LastIndexOf(')', StringComparison.Ordinal);
        string prefix = pid.ToString(CultureInfo.InvariantCulture) + " (";
        if (bootId == Guid.Empty || pid <= 0 || end < prefix.Length || !stat.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new FormatException("Invalid Linux process record.");
        }
        string[] fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || !ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out ulong ticks))
        {
            throw new FormatException("Missing Linux process start time.");
        }
        return new(bootId, ticks);
    }

    /// <summary>旧版の稼働応答に起動回がなければ、欠落したまま返します。</summary>
    /// <returns>応答元から受け取ったプロセス情報です。</returns>
    public static ProcessIdentity FromHealth(JsonElement body)
    {
        ProcessIdentity result = new(body.GetProperty("processId").GetInt32(), body.GetProperty("processStartedAt").GetDateTimeOffset());
        string key = "linuxStart";
        if (body.TryGetProperty(key, out JsonElement start))
        {
            return result with { LinuxStart = start.Deserialize<LinuxProcessStart>(ContractJson.Options) };
        }
        return result;
    }
}
