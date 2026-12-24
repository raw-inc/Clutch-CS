using System.Diagnostics;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Cluster;

/// <summary>参加者と受付期限の検証では時刻を固定し、復旧の確認では進めます。</summary>
internal sealed class RequestTestClock : TimeProvider
{
    private readonly Lock gate = new();
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private DateTimeOffset origin = TimeProvider.System.GetUtcNow();
    private TimeSpan advanced;

    /// <summary>経過時間を TimeSpan と同じ単位で返します。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>送受信で使う単調時計は、PC の日時補正では進めません。</summary>
    /// <returns>試験で進めた分と、固定していない間に経過した時間の合計です。</returns>
    public override long GetTimestamp()
    {
        using (gate.EnterScope())
        {
            return (elapsed.Elapsed + advanced).Ticks;
        }
    }

    /// <summary>受付期限とPeerの観測に同じ時刻を返します。</summary>
    /// <returns>固定中の時刻、または経過時間を反映したUTC時刻です。</returns>
    public override DateTimeOffset GetUtcNow()
    {
        using (gate.EnterScope())
        {
            return origin + elapsed.Elapsed + advanced;
        }
    }

    /// <summary>開始前に参加者や受付期限が変わらないよう、試験時刻を固定します。</summary>
    internal void Freeze()
    {
        using (gate.EnterScope())
        {
            // UTC だけを固定すると、送信側の期限換算や受信側の受付判定で待ち時間を消費します。
            // 初期参加や復旧には時間の経過が必要なので、要求の受付や複製先の確定を待つ間だけ止めます。
            elapsed.Stop();
        }
    }

    /// <summary>指定時間だけ進め、結果照会やPeer復旧に必要な時計を再開します。</summary>
    internal void AdvanceAndResume(TimeSpan amount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(amount, TimeSpan.Zero);
        using (gate.EnterScope())
        {
            advanced += amount;
            elapsed.Start();
        }
    }

    /// <summary>PC の時刻ずれや補正を再現するため、UTC 日時だけを変更します。</summary>
    internal void AdjustUtc(TimeSpan offset)
    {
        using (gate.EnterScope())
        {
            origin += offset;
        }
    }
}
