using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>起動前に保存する対象と受付 ID です。アプリ引数と出力本文は保存しません。</summary>
internal sealed record TerminalOperation(Guid OperationId, Guid? PlanId, string ClusterId, string CreatedBy, string Fingerprint,
    DateTimeOffset AcceptedAt, IReadOnlyList<TerminalStep> Steps)
{
    /// <summary>未確認の対象がある間は、確定した失敗だけで全体の結果を決めません。</summary>
    /// <returns>CLI に返す集計と各アプリの結果です。</returns>
    internal TerminalReply Report(IReadOnlyList<TerminalResult> results, bool accepted = false)
    {
        int succeeded = Count("succeeded"), unknown = Count("unknown"), running = Count("running");
        int failed = Count("failed"), notStarted = Count("notStarted"), cancelled = Count("cancelled");
        (string outcome, int code) = (unknown, running, succeeded == results.Count) switch
        {
            (not 0, _, _) => ("unknown", 5),
            (_, not 0, _) => ("running", 5),
            (_, _, true) => ("succeeded", 0),
            _ => ("failed", 4),
        };
        if (accepted)
        {
            code = 0;
        }
        return TerminalReply.Create(code, new
        {
            OperationId, PlanId, ClusterId, outcome, exitCode = code, accepted,
            summary = new { total = results.Count, notStarted, running, succeeded, failed, unknown, cancelled },
            results,
        });

        int Count(string state) => results.Count(item => string.Equals(item.Outcome, state, StringComparison.Ordinal));
    }
}
