using System.Diagnostics;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>参加・離脱・再参加と、保存拒否を解除した後の担当確定を別々に計測します。</summary>
internal sealed class ReassignmentWindow(ITestOutputHelper output, TimeProvider clock) : IDisposable
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    // 参加待ちの各工程には従来の上限を使います。担当確定の時間には含めません。
    internal static readonly TimeSpan Preparation = TimeSpan.FromSeconds(20);

    // 相手は 1 台です。準備と確定のほか、応答を受け取れない場合の準備照会と結果照会を見込みます。
    private static readonly TimeSpan Exchange = RequestTimeout * 4 + Poll;

    // SourcePcAssignments は同じ条件の失敗に対し 1、2、4、以降 5 秒の間隔を置きます。
    // 間隔が上限に達した後の巡回と、保存後の再確認までを対象にします。
    private static readonly int[] RetrySeconds = [1, 2, 4, 5];
    internal static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(RetrySeconds.Sum()) + Exchange * RetrySeconds.Length + RequestTimeout;

    // 工程の時計を試験で進める場合も、実時間の上限は必ず残します。
    private readonly CancellationTokenSource overall = new(Preparation * 3 + Confirmation);
    private readonly HashSet<Guid> observed = [];
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private CancellationTokenSource? phase;
    private CancellationTokenSource? linked;
    private string? name;
    private TimeSpan started;

    internal CancellationToken Token => linked!.Token;

    internal int Refusals
    {
        get; private set;
    }

    private bool PhaseExpired => phase?.IsCancellationRequested == true && !overall.IsCancellationRequested;

    /// <summary>直前の待機を終了し、次の工程の開始時点から期限を測ります。</summary>
    internal void Begin(string next, TimeSpan limit)
    {
        End();
        overall.Token.ThrowIfCancellationRequested();
        name = next;
        started = elapsed.Elapsed;
        phase = new(limit, clock);
        linked = CancellationTokenSource.CreateLinkedTokenSource(phase.Token, overall.Token);
        Record($"start limit={limit}");
    }

    /// <summary>試験の出力に、全体および現在の工程の経過時間と最後に確認した状態を残します。</summary>
    internal void Record(string detail) => output.WriteLine($"elapsed={elapsed.Elapsed} phase={name} duration={elapsed.Elapsed - started} {detail}");

    /// <summary>同じ操作の再読を新しい保存として数えず、操作ごとの判断と再試行の目安を記録します。</summary>
    /// <returns>確定処理に影響しないよう、保存済みの結果だけを参照します。</returns>
    internal async Task ObserveOperationsAsync(SqliteRepository repository, CancellationToken cancellationToken)
    {
        const string conflict = "Persistence.VersionConflict";
        IReadOnlyList<DurableEntry> entries = await repository.ListAsync("cluster:operations", cancellationToken).ConfigureAwait(true);
        foreach (DurableEntry entry in entries)
        {
            if (entry.Value?.Json.Deserialize<DurableReceipt>() is not { } receipt || !observed.Add(receipt.OperationId))
            {
                continue;
            }
            Record($"operation={receipt.OperationId:N} result={receipt.Outcome}/{receipt.Reason}");
            if (receipt.Outcome == EOutcome.Failed && string.Equals(receipt.Reason, conflict, StringComparison.Ordinal))
            {
                // 担当候補と版が変わらない場合の目安です。実際の再試行は製品側の判断に任せます。
                Refusals++;
                int seconds = RetrySeconds[Math.Min(Refusals, RetrySeconds.Length) - 1];
                Record($"conflicts={Refusals} estimatedRetryAt={elapsed.Elapsed + TimeSpan.FromSeconds(seconds)}");
            }
        }
    }

    /// <summary>終了後のタイマーが次の処理に影響しないようにします。</summary>
    private void End()
    {
        if (linked is null)
        {
            return;
        }
        Record($"end expired={PhaseExpired} overallExpired={overall.IsCancellationRequested}");
        linked.Dispose();
        phase!.Dispose();
    }

    /// <summary>最後の工程と試験全体の期限を解除します。</summary>
    public void Dispose()
    {
        End();
        overall.Dispose();
    }
}
