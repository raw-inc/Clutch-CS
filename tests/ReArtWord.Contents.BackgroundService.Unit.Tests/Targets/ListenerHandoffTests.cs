using System.Runtime.CompilerServices;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;
using ListenerPeer = ReArtWord.Contents.BackgroundService.Unit.Tests.Targets.SourceAssignmentMembershipTests.ListenerPeer;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>参加通知を先に渡し、担当の保存や同期が完了しない状態で入力を照合します。</summary>
public sealed class ListenerHandoffTests
{
    private const string Workflow = "listeners";
    private const string Timer = "timer";

    /// <summary>分断中に独立して開始したセッションだけを維持し、担当の確定記録には使いません。</summary>
    /// <returns>次の担当が決まらない間の実セッションと保存結果の検証です。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejoinKeepsOnlyExistingListenersAsync(bool bothListening)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 90);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        await b.ApplyAsync(true);
        await a.RefreshAsync();
        await b.RefreshAsync();
        Guid session = Assert.Single(a.Listening).Id;
        Guid other = Assert.Single(b.Listening).Id;
        SourcePcAssignment first = await a.StoredAsync();
        SourcePcAssignment second = await b.StoredAsync();
        Assert.NotEqual(first.OperationId, second.OperationId);
        if (!bothListening)
        {
            await b.ApplyAsync(false);
            await b.WaitForStopAsync();
        }

        a.Observe(b, "a");
        b.Observe(a, "a");
        Assert.Equal("a", a.Cluster.CoordinatorId);
        Assert.Equal("a", b.Cluster.CoordinatorId);
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        Assert.Null(b.Assignments.Read(Workflow, Timer));

        // 設定の再反映などで、担当の再照合より先に受信中の対象が確認されることがあります。
        await a.Sources.ReconcileAsync();
        if (!bothListening)
        {
            await b.ApplyAsync(true);
        }

        for (int pass = 0; pass < 3; pass++)
        {
            await b.RefreshAsync();
            await a.RefreshAsync();
            Assert.Equal(session, Assert.Single(a.Listening).Id);
            Assert.Equal("source.handoffListening", Assert.Single(a.Sources.AutomaticSourceProblems).ReasonCode);
            if (bothListening)
            {
                Assert.Equal(other, Assert.Single(b.Listening).Id);
                Assert.Equal("source.handoffListening", Assert.Single(b.Sources.AutomaticSourceProblems).ReasonCode);
            }
            else
            {
                Assert.Empty(b.Listening);
                Assert.Equal("source.assignmentMembership", Assert.Single(b.Sources.AutomaticSourceProblems).ReasonCode);
            }
            Assert.Null(a.Assignments.Read(Workflow, Timer));
            Assert.Null(b.Assignments.Read(Workflow, Timer));
        }
        Assert.Equal(first.OperationId, (await a.StoredAsync()).OperationId);
        Assert.Equal(second.OperationId, (await b.StoredAsync()).OperationId);
    }

    /// <summary>自動実行を一度無効にした場合、古い担当の記録で新しいセッションを開始しません。</summary>
    /// <returns>有効化し直しても担当確定まで双方に待ち受けがないことの確認です。</returns>
    [Fact]
    public async Task ReenablingNeverRevivesEitherLocalDecisionAsync()
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 90);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        foreach (ListenerPeer peer in new[] { a, b })
        {
            await peer.ApplyAsync(true);
            await peer.RefreshAsync();
            Assert.Single(peer.Listening);
            await peer.ApplyAsync(false);
            await peer.WaitForStopAsync();
        }
        a.Observe(b, "a");
        b.Observe(a, "a");
        foreach (ListenerPeer peer in new[] { a, b })
        {
            await peer.ApplyAsync(true);
            await peer.RefreshAsync();
            Assert.Empty(peer.Listening);
            Assert.Null(peer.Assignments.Read(Workflow, Timer));
            Assert.False(Assert.Single(peer.Sources.AutomaticSourceProblems).IsContinuing);
        }
    }

    /// <summary>選出が照合の途中で変わっても古い担当を確定せず、競合も無断で解消しません。</summary>
    /// <returns>有効な受信の継続と、担当記録の保持を別々に検証します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingCoordinatorKeepsTheListenerButNotTheStaleDecisionAsync(bool conflict)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 110);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        await a.RefreshAsync();
        Guid session = Assert.Single(a.Listening).Id;
        SourcePcAssignment before = await a.StoredAsync();
        if (conflict)
        {
            await b.ApplyAsync(true);
            await b.RefreshAsync();
            Assert.False(await a.Store.ImportAsync(await b.Store.ExportAsync()));
        }
        a.DuringObservation = () => a.Observe(b, "b");
        await a.RefreshAsync();
        Assert.Equal("b", a.Cluster.CoordinatorId);
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        Assert.Equal("source.handoffListening", Assert.Single(a.Sources.AutomaticSourceProblems).ReasonCode);
        Assert.Equal(session, Assert.Single(a.Listening).Id);
        Assert.Equal(before.OperationId, (await a.StoredAsync()).OperationId);
        int count = conflict ? 2
                             : 0;
        Assert.Equal(count, (await a.Store.GetConflictsAsync(SourcePcAssignments.ScopePrefix + Workflow)).Count);
    }

    /// <summary>引き継ぎ中であっても、人が止めた入力や新しい設定から外れた入力を維持しません。</summary>
    /// <returns>停止したセッションが照合で復活しないことを確認します。</returns>
    [Theory]
    [InlineData("stop")]
    [InlineData("disable")]
    [InlineData("exclude")]
    [InlineData("maintenance")]
    [InlineData("dependency")]
    public async Task HandoffDoesNotOverrideStopsAsync(string cause)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 110);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        await a.RefreshAsync();
        Guid session = Assert.Single(a.Listening).Id;
        a.Observe(b, "b");
        await a.RefreshAsync();
        Assert.Equal(session, Assert.Single(a.Listening).Id);
        switch (cause)
        {
            case "stop":
                Assert.Equal(EOutcome.Succeeded, (await a.Sources.StopAsync(Workflow, Timer, sourceId: session)).Outcome);
                break;
            case "disable":
                await a.ApplyAsync(false);
                break;
            case "exclude":
                await a.ApplyAsync(true, onlyB: true);
                break;
            case "maintenance":
                a.Sources.AdmissionCheck = () => "maintenance";
                break;
            case "dependency":
                a.Sources.DependencyCheck = (_, _) => "configuration.conflict";
                break;
        }
        await a.RefreshAsync();
        await a.WaitForStopAsync();
        await a.RefreshAsync();
        Assert.Empty(a.Listening);
        Assert.DoesNotContain(a.Sources.AutomaticSourceProblems, problem => problem.IsContinuing);
    }
}
