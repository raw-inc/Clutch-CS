using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>同じ操作に複数の対象がある場合も、確認が必要な版だけを保護します。</summary>
public sealed class PendingCommitHistoryTests
{
    /// <summary>解消操作の二番目の親に確認待ちがあり、先頭の親にはありません。</summary>
    [Theory]
    [InlineData("state:cluster", "cue", true)]
    [InlineData("state:cluster", "other", false)]
    [InlineData("workflow:other", "cue", false)]
    public void OnlyAnActualParentOnTheSameKeyNeedsProtection(string scope, string key, bool expected)
    {
        Guid operation = Guid.NewGuid();
        string version = operation.ToString("N");
        DurableReceipt pending = new(operation, "original", EOutcome.Unknown,
            [new("state:cluster", "cue", version, NodeValue.FromObject(42))], PreparedCommit.ConflictReason);
        PendingCommitHistory history = new(id => id == operation ? pending
                                                                 : null);
        Guid resolution = Guid.NewGuid();
        string first = Guid.NewGuid().ToString("N");
        DurableEntry child = new(scope, key, resolution.ToString("N"), null, first, [first, version]);
        Assert.Equal(expected, history.Required(new(resolution, "resolution", EOutcome.Succeeded, [child])));
    }

    /// <summary>破損した親参照が循環しても、操作を確認待ちと誤認せず保守を終えます。</summary>
    [Fact]
    public void CyclicVersionsDoNotCauseRepeatedReads()
    {
        Guid id = Guid.NewGuid();
        string version = id.ToString("N");
        DurableReceipt cycle = new(id, "cycle", EOutcome.Succeeded, [new("state:cluster", "cue", version, null, version)]);
        int calls = 0;
        PendingCommitHistory history = new(_ =>
        {
            Assert.Equal(0, calls++);
            return cycle;
        });

        Assert.False(history.Required(cycle));
        Assert.False(history.Required(cycle));
        Assert.Equal(1, calls);
    }
}
