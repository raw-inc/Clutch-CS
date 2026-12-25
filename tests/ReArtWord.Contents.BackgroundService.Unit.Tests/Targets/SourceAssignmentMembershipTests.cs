using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Resources;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>参加通知の受理と DB の同期を分け、待ち受けの選択中に参加者が変わる順序を固定します。</summary>
public sealed class SourceAssignmentMembershipTests
{
    private const string Workflow = "listeners";
    private const string Timer = "timer";
    private static string Scope => SourcePcAssignments.ScopePrefix + Workflow;

    /// <summary>両側が単独運転で担当を確定した後、同期できない間はそれぞれの成功を開始許可に使いません。</summary>
    /// <returns>再開時と継続中の両方で、担当の分岐を診断できることを確認します。</returns>
    [Theory(Skip = "旧仕様では再合流時に受信中の両側を停止しました。継続と再開を ListenerHandoffTests で分けて検証します。")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalSuccessDoesNotAuthorizeBothListenersAfterRejoinAsync(bool toggle)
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
            if (toggle)
            {
                await peer.ApplyAsync(false);
                await peer.WaitForStopAsync();
            }
        }
        SourcePcAssignment first = await a.StoredAsync();
        SourcePcAssignment second = await b.StoredAsync();
        Assert.NotEqual(first.OperationId, second.OperationId);
        a.Observe(b, "a");
        b.Observe(a, "a");
        Assert.Equal("a", a.Cluster.CoordinatorId);
        Assert.Equal("a", b.Cluster.CoordinatorId);
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        Assert.Null(b.Assignments.Read(Workflow, Timer));
        if (toggle)
        {
            await a.ApplyAsync(true);
            await b.ApplyAsync(true);
        }
        for (int pass = 0; pass < 3; pass++)
        {
            await b.RefreshAsync();
            await a.RefreshAsync();
        }
        foreach (ListenerPeer peer in new[] { a, b })
        {
            await peer.WaitForStopAsync();
            Assert.Empty(peer.Listening);
            Assert.Null(peer.Assignments.Read(Workflow, Timer));
            Assert.Single(peer.Sources.AutomaticSourceProblems);
        }
        Assert.Equal("source.assignmentMembership", Assert.Single(b.Sources.AutomaticSourceProblems).ReasonCode);
        Assert.Equal(first.OperationId, (await a.StoredAsync()).OperationId);
        Assert.Equal(second.OperationId, (await b.StoredAsync()).OperationId);
    }

    /// <summary>観測の取得中に参加した実体を、取得前の確認集合で担当にすることはできません。</summary>
    /// <returns>Coordinator の交代と、Coordinator が変わらず確認集合だけが変わる場合の両方を検証します。</returns>
    [Theory]
    [InlineData(110)]
    [InlineData(90)]
    public async Task JoiningDuringObservationCannotMixTwoMembershipsAsync(int priority)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, priority);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        string owner = priority == 110 ? "b"
                                       : "a";
        a.DuringObservation = () => a.Observe(b, owner);
        await a.RefreshAsync();
        Assert.Equal(owner, a.Cluster.CoordinatorId);
        Assert.Null(await a.Store.ReadAsync(Scope, Timer));
        Assert.Null(await b.Store.ReadAsync(Scope, Timer));
        Assert.Empty(await a.Store.ListAsync("cluster:operations"));
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        Assert.Equal("source.assignmentMembership", Assert.Single(a.Sources.AutomaticSourceProblems).ReasonCode);
    }

    /// <summary>参加者一覧の取得後と準備受理後に C を入れ替え、遅着した旧実体には担当を戻しません。</summary>
    /// <returns>担当保存の有無、確認対象、再有効化した待受の保留を照合します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThirdPeerReplacementCannotActivateAnEarlierSelectionAsync(bool prepared)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        CommitObserver store = new();
        ListenerPeer a = new(files.Root, "a", port, 100, store);
        ListenerPeer b = new(files.Root, "b", port, 90);
        ListenerPeer old = new(files.Root, "c", port, 80);
        ListenerPeer current = new(files.Root, "c", port, 110);
        await using ConfiguredAsyncDisposable first = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable second = b.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable previous = old.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable replacement = current.ConfigureAwait(true);
        await b.ApplyAsync(true, includeThird: true);
        await b.RefreshAsync();
        Assert.Single(b.Listening);
        await b.ApplyAsync(false, includeThird: true);
        await b.WaitForStopAsync();
        a.Observe(b, "a", EPeerStatus.Detached);
        a.Observe(old, "a", EPeerStatus.Detached);
        await a.ApplyAsync(true, includeThird: true);
        int changes = 0;
        void Replace()
        {
            changes++;
            a.Observe(current, "c");
            b.Observe(current, "c");
            Assert.False(a.TryObserve(old, "a", EPeerStatus.Ready, 2));
        }
        if (prepared)
        {
            store.BeforeCommit = Replace;
        }
        else
        {
            a.DuringObservation = Replace;
        }
        await a.RefreshAsync();
        Assert.Equal(1, changes);
        Assert.Equal("c", a.Cluster.CoordinatorId);
        Assert.Equal(current.Cluster.LocalInstanceId, Assert.Single(a.Cluster.GetPeers(), peer => peer.PeerId is "c").InstanceId);
        Assert.Empty(a.Listening);
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        if (prepared)
        {
            SourcePcAssignment saved = await a.StoredAsync();
            Assert.Equal(a.Cluster.LocalInstanceId, Assert.Single(saved.ConfirmedPeers).InstanceId);
            Assert.Equal(a.Cluster.LocalInstanceId, Assert.Single(saved.Targets).InstanceId);
            Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(saved.OperationId))?.Outcome);
            Assert.Null(await current.Store.ReadReceiptAsync(saved.OperationId));
        }
        else
        {
            Assert.Null(await store.ReadAsync(Scope, Timer));
        }
        await b.ApplyAsync(true, includeThird: true);
        await b.RefreshAsync();
        Assert.Null(b.Assignments.Read(Workflow, Timer));
        Assert.Empty(b.Listening);
        Assert.Equal("source.assignmentMembership", Assert.Single(b.Sources.AutomaticSourceProblems).ReasonCode);
    }

    /// <summary>担当権を失い、同じ実体が再選出されても、前の世代で始めた選択は使いません。</summary>
    /// <returns>次の巡回でのみ、新しい世代の担当を保存できることを確認します。</returns>
    [Fact]
    public async Task ReturningToTheSameCoordinatorStillInvalidatesTheSelectionAsync()
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 110);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        a.DuringObservation = () =>
        {
            a.Observe(b, "b");
            Assert.Equal("b", a.Cluster.CoordinatorId);
            a.Observe(b, "a", EPeerStatus.Detached, 2);
        };

        await a.RefreshAsync();
        Assert.Equal("a", a.Cluster.CoordinatorId);
        Assert.Null(await a.Store.ReadAsync(Scope, Timer));
        Assert.Empty(a.Listening);
        a.DuringObservation = null;
        await a.RefreshAsync();
        Assert.Equal(a.Cluster.LocalInstanceId, Assert.Single((await a.StoredAsync()).Targets).InstanceId);
        Assert.Single(a.Listening);
    }

    /// <summary>旧版で自分を担当とする変更が別の Peer だけに確認された場合、その記録で開始しません。</summary>
    /// <returns>同じ Peer 名の別実体を確認した場合も含め、現在の自分が未確認なら保留します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyTargetOutsideTheConfirmedInstancesCannotStartAsync(bool replaced)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 90);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await b.ApplyAsync(true);
        b.Observe(a, "a");
        PeerInfo coordinator = Assert.Single(a.Cluster.GetPeers());
        PeerInfo local = b.Cluster.GetPeers().Single(peer => peer.InstanceId == b.Cluster.LocalInstanceId);
        PeerInfo[] members = replaced ? [coordinator, local with { InstanceId = Guid.NewGuid() }]
                                      : [coordinator];
        string choice = b.Sources.GetEffective(Workflow)!.PcSelectionRevisions![Timer];
        SourcePcAssignment old = new(Guid.NewGuid(), Workflow, Timer, choice, [local], new(local.LastSeen, [local.HostId], []), members);
        Assert.Equal(EOutcome.Succeeded, (await b.Store.ApplyBatchAsync(old.OperationId, [new(Scope, Timer, null, NodeValue.FromObject(old))])).Outcome);
        await b.RefreshAsync();
        Assert.Null(b.Assignments.Read(Workflow, Timer));
        Assert.Empty(b.Listening);
        Assert.Equal("source.assignmentMembership", Assert.Single(b.Sources.AutomaticSourceProblems).ReasonCode);
        Assert.Equal(old.OperationId, (await b.StoredAsync()).OperationId);
    }

    /// <summary>保存済み担当の再利用と、全候補を指定する解消にも、最初の担当決定と同じ参加条件を適用します。</summary>
    /// <returns>確認の途中で交代したとき、古い操作を公開せず、候補を削除しないことを確認します。</returns>
    [Theory(Skip = "旧仕様では担当を決め直す間、既存の受信も停止しました。選出の交代と受信の継続は ListenerHandoffTests で検証します。")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReuseAndResolutionRecheckTheOwnerAsync(bool conflict)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 110);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        await a.RefreshAsync();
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
        Assert.Equal("source.assignmentMembership", Assert.Single(a.Sources.AutomaticSourceProblems).ReasonCode);
        await a.WaitForStopAsync();
        Assert.Equal(before.OperationId, (await a.StoredAsync()).OperationId);
        int count = conflict ? 2
                             : 0;
        Assert.Equal(count, (await a.Store.GetConflictsAsync(Scope)).Count);
    }

    /// <summary>元の集合で受理された保存は、確定中に交代しても別の参加者へ送り直しません。</summary>
    /// <returns>元の成功記録は維持し、交代前の担当を新しい待ち受けに使わないことを確認します。</returns>
    [Fact]
    public async Task MembershipChangeDuringCommitKeepsTheOriginalResultButNotTheListenerAsync()
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        CommitObserver store = new();
        ListenerPeer a = new(files.Root, "a", port, 100, store);
        ListenerPeer b = new(files.Root, "b", port, 110);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await a.ApplyAsync(true);
        store.AfterCommit = () => a.Observe(b, "b");
        await a.RefreshAsync();
        SourcePcAssignment saved = await a.StoredAsync();
        Assert.Equal("b", a.Cluster.CoordinatorId);
        Assert.Equal(a.Cluster.LocalInstanceId, Assert.Single(saved.ConfirmedPeers).InstanceId);
        Assert.Equal(a.Cluster.LocalInstanceId, Assert.Single(saved.Targets).InstanceId);
        Assert.Equal(EOutcome.Succeeded, (await store.ReadReceiptAsync(saved.OperationId))?.Outcome);
        Assert.Null(a.Assignments.Read(Workflow, Timer));
        Assert.Empty(a.Listening);
        Assert.Equal("source.assignmentMembership", Assert.Single(a.Sources.AutomaticSourceProblems).ReasonCode);
        await a.RefreshAsync();
        Assert.Equal(saved.OperationId, (await a.StoredAsync()).OperationId);
        Assert.Null(await b.Store.ReadReceiptAsync(saved.OperationId));
        Assert.Single(await store.ListAsync("cluster:operations"));
    }

    /// <summary>候補に含まれない PC が Coordinator になっても、既存の受信を中断しません。</summary>
    /// <returns>同じ担当の版とセッションを保つことを確認します。</returns>
    [Fact]
    public async Task UnrelatedCoordinatorDoesNotRestartTheOnlyEligibleListenerAsync()
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 90);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        await b.ApplyAsync(true, onlyB: true);
        await b.RefreshAsync();
        Guid session = Assert.Single(b.Listening).Id;
        Guid operation = (await b.StoredAsync()).OperationId;
        b.Observe(a, "a");
        Assert.Equal("a", b.Cluster.CoordinatorId);
        await b.RefreshAsync();
        Assert.Equal(session, Assert.Single(b.Listening).Id);
        Assert.Empty(b.Sources.AutomaticSourceProblems);
        Assert.Equal(operation, (await b.StoredAsync()).OperationId);
    }

    /// <summary>明示離脱した直後、他の Peer の Ready 通知が残っていても共有担当を作りません。</summary>
    /// <returns>一台指定でも全台指定でも、ローカルの担当と確認先は自身だけです。</returns>
    [Theory]
    [InlineData(EPcExecutionMode.One)]
    [InlineData(EPcExecutionMode.All)]
    public async Task DetachedSelectionIgnoresRemoteReadyPeersAsync(EPcExecutionMode mode)
    {
        using MediaTestFiles files = new();
        int port = LargeSynchronizationTests.Port();
        ListenerPeer a = new(files.Root, "a", port, 100);
        ListenerPeer b = new(files.Root, "b", port, 90);
        await using ConfiguredAsyncDisposable left = a.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable right = b.ConfigureAwait(true);
        b.Observe(a, "a");
        await b.Cluster.DetachAsync();
        await b.ApplyAsync(true, mode: mode);
        await b.Assignments.RefreshAsync();
        Assert.Null(await b.Store.ReadAsync(Scope, Timer));
        DurableEntry local = Assert.IsType<DurableEntry>(await b.Store.ReadAsync("peer:b:" + Scope, Timer));
        SourcePcAssignment saved = local.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
        Assert.Equal(b.Cluster.LocalInstanceId, Assert.Single(saved.Targets).InstanceId);
        Assert.Equal(b.Cluster.LocalInstanceId, Assert.Single(saved.ConfirmedPeers).InstanceId);
        Assert.Equal(b.Cluster.LocalInstanceId, Assert.Single(b.Assignments.Read(Workflow, Timer)!.Peers).InstanceId);
        await b.Cluster.RejoinAsync();
        Assert.Null(b.Assignments.Read(Workflow, Timer));
    }

    /// <summary>全台指定に低負荷選択と固定の PC 選択を接続している場合、復帰した固定の PC も含めます。</summary>
    /// <returns>以前の測定で選んだ A は維持し、明示的に指定された B の新しい実体だけを追加します。</returns>
    [Fact]
    public async Task AllRestoresAnExplicitHostWithoutMovingTheResourceSelectionAsync()
    {
        ManualSafetyFixture fixture = new();
        await using ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        await fixture.StartAsync("a", true);
        await fixture.StartAsync("b");
        await ManualSafetyFixture.WaitForPairAsync(fixture.Peers["a"], fixture.Peers["b"]);
        await fixture.StopAsync("b");
        await fixture.WaitForStatesAsync("a", [("b", EPeerStatus.Unavailable)]);
        PeerCluster a = fixture.Peers["a"];
        NodeRegistry registry = new([new PcSelectionNode(), new LowestResourcePcNode(), new ScheduleNode()]);
        WorkflowEngine engine = new(registry, a, a);
        SourceSupervisor sources = new(registry, a, engine, new(a));
        await using ConfiguredAsyncDisposable sessions = sources.ConfigureAwait(true);
        WorkflowDefinition definition = new(Workflow, "Timer", [
            new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["b"]}""")),
            new("cpu", PcSelectionPorts.LowestNode, NodeSettings.Schema("""{"resource":"cpu"}""")),
            new(Timer, "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true, PcExecution: EPcExecutionMode.All),
        ], [new("pc", "value", Timer, PcSelectionPorts.Execution), new("cpu", "value", Timer, PcSelectionPorts.Execution)], Enabled: true);
        Dictionary<string, ResourceSample> samples = new(StringComparer.Ordinal);
        SourcePcAssignments assignments = new(a, fixture.Repositories["a"], sources, registry, () => samples);
        engine.Targets.SourceTargets = assignments.Read;
        await sources.ApplyAsync(Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow));
        samples["a"] = new(Guid.NewGuid(), "a", DateTimeOffset.UtcNow, [new("cpu.usage", "machine", 20, "percent")], InstanceId: a.LocalInstanceId);
        await assignments.RefreshAsync();
        SourcePcAssignment initial = Assert.Single(assignments.Checks).Assignment!;
        Assert.Equal(a.LocalInstanceId, Assert.Single(initial.Targets).InstanceId);

        await fixture.StartAsync("b");
        PeerCluster b = fixture.Peers["b"];

        // B が停止中に A が確定した版を引き継ぐ前に再選択すると、比較更新の前提がそろいません。
        await ManualSafetyFixture.WaitForTransferAsync(a, b, fixture.Repositories["b"], (Scope, Timer, initial.OperationId.ToString("N")));
        await ManualSafetyFixture.WaitAsync(() => a.CanReconfirm(a.CoordinatorRevision, a.GetPeers(), []));
        samples.Clear();
        samples["b"] = new(Guid.NewGuid(), "b", DateTimeOffset.UtcNow, [new("cpu.usage", "machine", 10, "percent")], InstanceId: b.LocalInstanceId);
        await assignments.RefreshAsync();
        SourcePcAssignment current = Assert.Single(assignments.Checks).Assignment!;
        Assert.Equal(new[] { a.LocalInstanceId, b.LocalInstanceId }.Order(), current.Targets.Select(peer => peer.InstanceId).Order());
        Assert.Equal(initial.Decision.Observations, current.Decision.Observations);
        Assert.Empty(current.Decision.CandidateProblems!);
        Assert.Equal(current.OperationId.ToString("N"), (await fixture.Repositories["b"].ReadAsync(Scope, Timer))!.Version);
        await assignments.RefreshAsync();
        Assert.Equal(current.OperationId, Assert.Single(assignments.Checks).Assignment!.OperationId);
    }

    /// <summary>一台だけを低負荷で選ぶ場合、選択時に計測できなかった比較対象の再参加も検出します。</summary>
    [Theory]
    [InlineData(EPcExecutionMode.One)]
    [InlineData(EPcExecutionMode.All)]
    public void IncludesAllPossibleResourceCompetitors(EPcExecutionMode mode)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PeerInfo a = new("a", Guid.NewGuid(), "host-a", "127.0.0.1", 12345, EPeerStatus.Ready, 10, now, now);
        PeerInfo b = a with { PeerId = "b", InstanceId = Guid.NewGuid(), HostId = "host-b" };
        SourcePcAssignment assigned = new(Guid.NewGuid(), Workflow, Timer, ContractJson.Hash("settings"), [a], new(now, [a.HostId], []), [a]);
        PcSelection nested = new(Lowest: new(EPcResource.Cpu), Within: [new(Lowest: new(EPcResource.Ram), Within: [new([a.HostId, b.HostId])])]);
        Assert.False(SourceAssignmentMembership.Covers(assigned, mode, [nested], [a, b]));
        Assert.False(SourceAssignmentMembership.Covers(assigned, mode, [new(Lowest: new(EPcResource.Cpu))], [a, b]));
        Assert.True(SourceAssignmentMembership.Covers(assigned, mode, [nested], [a, b with { Status = EPeerStatus.Unavailable }]));
        Assert.True(SourceAssignmentMembership.Covers(assigned with { ConfirmedPeers = [a, b] }, mode, [nested], [a, b]));
        Assert.False(SourceAssignmentMembership.Covers(assigned with { ConfirmedPeers = [a, b] }, mode, [nested], [a, b with { InstanceId = Guid.NewGuid() }]));
        Assert.False(SourceAssignmentMembership.Covers(assigned with { ConfirmedPeers = [b] }, mode, [nested], [a, b]));
    }

    /// <summary>全台指定は Host ごとに一回です。別の PC の追加と同一 PC 内の担当競合を区別します。</summary>
    [Fact]
    public void AllKeepsOtherHostsListeningButChecksCompetingPeersOnTheSameHost()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PeerInfo first = new("a", Guid.NewGuid(), "host-a", "127.0.0.1", 12345, EPeerStatus.Ready, 10, now, now);
        PeerInfo other = first with { PeerId = "b", InstanceId = Guid.NewGuid(), HostId = "host-b", Status = EPeerStatus.Degraded };
        PeerInfo sameHost = other with { HostId = first.HostId };
        SourcePcAssignment saved = new(Guid.NewGuid(), Workflow, Timer, ContractJson.Hash("settings"), [first], new(now, [first.HostId], []), [first]);
        PcSelection[] choices = [new(AllHosts: true)];
        Assert.True(SourceAssignmentMembership.Covers(saved, EPcExecutionMode.All, choices, [first, other]));
        Assert.False(SourceAssignmentMembership.Covers(saved, EPcExecutionMode.All, choices, [first, sameHost]));
        Assert.True(SourceAssignmentMembership.Covers(saved with { ConfirmedPeers = [first, sameHost] }, EPcExecutionMode.All, choices, [first, sameHost]));
    }

    /// <summary>実際の確定処理と呼出元への応答の間に参加通知を差し込みます。</summary>
    private sealed class CommitObserver : DurableRepository
    {
        private readonly RepositoryDocument document = new();

        internal Action? BeforeCommit
        {
            get; set;
        }

        internal Action? AfterCommit
        {
            get; set;
        }

        /// <summary>予約の確定直前または確定後に通知を受け付け、元の保存規則は維持します。</summary>
        /// <returns>元操作の確定結果です。</returns>
        public override async ValueTask<DurableReceipt> CommitAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            BeforeCommit?.Invoke();
            DurableReceipt result = await base.CommitAsync(operationId, cancellationToken).ConfigureAwait(false);
            AfterCommit?.Invoke();
            return result;
        }

        /// <summary>通信を開始していない試験用 Peer 一台の保存先です。</summary>
        /// <returns>準備・確定と照会に共通の保存結果です。</returns>
        private protected override T Access<T>(Func<RepositoryDocument, T> operation, bool write) => operation(document);
    }

    /// <summary>通知だけを手動で渡し、通信の遅延や同期処理の偶然の順序に依存しない試験用 Peer です。</summary>
    internal sealed class ListenerPeer : IAsyncDisposable
    {
        private readonly NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        private readonly PeerMembership membership;

        /// <summary>Peer ごとに独立した SQLite と待ち受けの実行環境を用意します。</summary>
        internal ListenerPeer(string root, string id, int port, int priority, DurableRepository? repository = null)
        {
            Store = repository ?? new SqliteRepository(Path.Combine(root, id + ".db"));
            Cluster = new(new("cluster", id, "host-" + id, "127.0.0.1", "127.255.255.255", port, priority, true, root), Store);
            membership = GetMembership(Cluster);
            membership.SetLocal(EPeerStatus.Ready);
            WorkflowEngine engine = new(registry, Cluster, Cluster);
            Sources = new(registry, Cluster, engine, new(Cluster));
            Assignments = new(Cluster, Store, Sources, registry, () =>
            {
                DuringObservation?.Invoke();
                return new Dictionary<string, ResourceSample>(StringComparer.Ordinal);
            });

            engine.Targets.SourceTargets = Assignments.Read;
        }

        internal PeerCluster Cluster
        {
            get;
        }

        internal DurableRepository Store
        {
            get;
        }

        internal SourceSupervisor Sources
        {
            get;
        }

        internal SourcePcAssignments Assignments
        {
            get;
        }

        internal Action? DuringObservation
        {
            get; set;
        }

        internal IEnumerable<SourceExecutionInfo> Listening => Sources.GetSources().Where(source => source.Status.State == ESourceState.Listening);

        /// <summary>バックグラウンド同期の開始前に、実際の参加通知だけを渡せるようにします。</summary>
        /// <returns>対象の Peer が選出と複製に使う参加情報です。</returns>
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "membership")]
        private static extern ref PeerMembership GetMembership(PeerCluster cluster);

        /// <summary>他方の実体と Coordinator の通知を反映します。</summary>
        internal void Observe(ListenerPeer other, string owner, EPeerStatus status = EPeerStatus.Ready, long sequence = 1)
            => Assert.True(TryObserve(other, owner, status, sequence));

        /// <summary>再起動前の通知が遅れて届いた場合は、受理されなかったことも検査します。</summary>
        /// <returns>参加情報を更新したかどうかです。</returns>
        internal bool TryObserve(ListenerPeer other, string owner, EPeerStatus status, long sequence)
        {
            PeerInfo peer = other.Cluster.GetPeers().Single(item => item.InstanceId == other.Cluster.LocalInstanceId);
            return membership.Observe(new(peer with { Status = status }, "different", owner, null, sequence), peer.Address);
        }

        /// <summary>試験中に発火しないタイマーを使い、自動待ち受けの有効状態を切り替えます。</summary>
        /// <returns>ワークフローの反映完了です。</returns>
        internal Task ApplyAsync(bool enabled, bool onlyB = false, EPcExecutionMode mode = EPcExecutionMode.One, bool includeThird = false, bool waitForAssignment = false)
        {
            JsonElement settings = onlyB ? NodeSettings.Schema("""{"mode":"selected","hostIds":["host-b"]}""")
                                         : NodeSettings.Schema("""{"mode":"selected","hostIds":["host-a","host-b"]}""");
            if (includeThird)
            {
                settings = NodeSettings.Schema("""{"mode":"selected","hostIds":["host-a","host-b","host-c"]}""");
            }
            WorkflowDefinition definition = new(Workflow, "Timer", [
                new("pc", PcSelectionPorts.SelectNode, settings),
                new(Timer, "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true, PcExecution: mode),
            ], [new("pc", "value", Timer, PcSelectionPorts.Execution)], Enabled: enabled) { WaitForListenerAssignmentOnRejoin = waitForAssignment };
            CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
            return Sources.ApplyAsync(plan);
        }

        /// <summary>Core と同じ順序で担当を照合し、待ち受けと診断を更新します。</summary>
        /// <returns>一巡の処理完了です。</returns>
        internal async Task RefreshAsync()
        {
            await Assignments.RefreshAsync().ConfigureAwait(false);
            await Sources.ReconcileAsync().ConfigureAwait(false);
            await Sources.UpdateAutomaticSourceProblemsAsync(Assignments.Checks).ConfigureAwait(false);
        }

        /// <summary>メモリに公開された担当とは別に、保存先の現在版を調べます。</summary>
        /// <returns>保存済みの担当です。</returns>
        internal async Task<SourcePcAssignment> StoredAsync()
        {
            DurableEntry entry = Assert.IsType<DurableEntry>(await Store.ReadAsync(Scope, Timer).ConfigureAwait(false));
            return Assert.IsType<SourcePcAssignment>(entry.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options));
        }

        /// <summary>無効化前のセッションを再開後の待ち受けと区別します。</summary>
        /// <returns>対象のタイマーが待ち受けを終了するまで待機します。</returns>
        internal Task WaitForStopAsync() => ManualSafetyFixture.WaitAsync(() => !Listening.Any());

        /// <summary>待ち受けを停止してから参加管理を終了します。</summary>
        /// <returns>試験用 Peer の終了処理です。</returns>
        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)Sources).DisposeAsync().ConfigureAwait(false);
            await ((IAsyncDisposable)Cluster).DisposeAsync().ConfigureAwait(false);
        }
    }
}
