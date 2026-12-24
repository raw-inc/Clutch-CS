using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>確認前の計画はメモリ上だけに保持します。</summary>
internal sealed record TerminalPlan(Guid Id, string Actor, long Created, TerminalCommand Command, IReadOnlyList<TerminalTarget> Targets)
{
    /// <summary>引数と対象を長時間保持しないため、確認は 5 分間有効です。</summary>
    internal bool Expired => TimeSpan.FromMinutes(5) <= Stopwatch.GetElapsedTime(Created);
}
