using System.Text.Json.Serialization;

namespace ReArtWord.Contents.BackgroundService.Contracts.Processes;

/// <summary>PIDの再利用を別プロセスとして識別する情報です。</summary>
/// <param name="ProcessId">OSが発行したPIDです。</param>
/// <param name="StartedAt">開始日時です。Linux では表示と履歴の時系列に使用します。</param>
public sealed record ProcessIdentity(int ProcessId, DateTimeOffset StartedAt)
{
    /// <summary>Linux の起動回です。旧記録や他の OS の JSON と操作ハッシュには追加しません。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinuxProcessStart? LinuxStart
    {
        get; init;
    }

    /// <summary>Linux の起動日時は観測プロセスによってずれるため、カーネルの識別値を比較します。</summary>
    /// <returns>同じ方式で記録した同一の実体なら true です。</returns>
    public bool Equals(ProcessIdentity? other)
    {
        if (other is null || ProcessId != other.ProcessId || LinuxStart != other.LinuxStart)
        {
            return false;
        }
        return LinuxStart is not null || StartedAt == other.StartedAt;
    }

    /// <summary>実体の照合に使う項目だけを含めます。</summary>
    /// <returns>同じ実体の観測に共通のハッシュです。</returns>
    public override int GetHashCode()
    {
        if (LinuxStart is not null)
        {
            return HashCode.Combine(ProcessId, LinuxStart);
        }
        return HashCode.Combine(ProcessId, StartedAt);
    }
}
