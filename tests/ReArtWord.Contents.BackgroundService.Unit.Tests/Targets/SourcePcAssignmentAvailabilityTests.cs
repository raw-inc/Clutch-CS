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
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Infrastructure.Resources;
using ReArtWord.Contents.BackgroundService.Nodes.Scheduling;
using ReArtWord.Contents.BackgroundService.Nodes.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Configuration;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Targets;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Targets;
using ReArtWord.Contents.BackgroundService.Unit.Tests.ClusterSynchronization;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Execution;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Resources;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Workflows;
using Xunit;
using Xunit.Abstractions;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Targets;

/// <summary>一時的に利用できないPCを共有担当として固定せず、復帰後の実体を採用します。</summary>
public sealed class SourcePcAssignmentAvailabilityTests(ITestOutputHelper output)
{
    /// <summary>新しい WF の初回配信待ちと、担当を確認できないまま再照会を終えた場合を区別します。</summary>
    /// <returns>通常の再照会で未確定が続いたときだけ警告し、別の PC に確定すれば解除します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FirstAssignmentCanArriveAfterTheWorkflowAsync(bool stillWaiting, bool changeSelection)
    {
        using MediaTestFiles files = new();
        string cluster = Guid.NewGuid().ToString("N");
        int port = LargeSynchronizationTests.Port();
        SqliteRepository store = new(Path.Combine(files.Root, "b.db"));
        PeerCluster first = Peer(new(Path.Combine(files.Root, "a.db")), files.Root, cluster, "a", port, true);
        PeerCluster second = Peer(store, files.Root, cluster, "b", port, false, priority: 90);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await first.StartAsync(timeout.Token).ConfigureAwait(true);
        await second.StartAsync(timeout.Token).ConfigureAwait(true);
        await WaitForMembershipAsync(first, second, EPeerStatus.Ready, timeout.Token).ConfigureAwait(true);
        NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
        WorkflowEngine engine = new(registry, second, second);
        SourceSupervisor sources = new(registry, second, engine, new(second));
        await using ConfiguredAsyncDisposable sourceLifetime = sources.ConfigureAwait(true);
        WorkflowDefinition definition = new("initial", "Timer", [
            new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["host-a"]}""")),
            new("timer", "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}"""), StartOnLoad: true),
        ], [new("pc", "value", "timer", PcSelectionPorts.Execution)], Enabled: true);
        CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition).Workflow);
        ResourceSelectionClock clock = new();
        SourcePcAssignments assignments = new(second, store, sources, registry, static () => new Dictionary<string, ResourceSample>(StringComparer.Ordinal), clock);
        engine.Targets.SourceTargets = assignments.Read;
        await sources.ApplyAsync(plan, timeout.Token).ConfigureAwait(true);
        await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
        Assert.Empty(sources.AutomaticSourceProblems);
        Assert.Null(assignments.Read("initial", "timer"));
        if (stillWaiting)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
            await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
            Assert.Equal("source.assignmentPending", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
        }
        PeerInfo owner = Assert.Single(first.GetPeers(), peer => peer.InstanceId == first.LocalInstanceId);
        SourcePcAssignment selected = new(Guid.NewGuid(), "initial", "timer", plan.PcSelectionRevisions!["timer"],
            [owner], new(clock.GetUtcNow(), [owner.HostId], []), first.GetPeers());
        string scope = SourcePcAssignments.ScopePrefix + "initial";
        DurableReceipt saved = await store.ApplyBatchAsync(selected.OperationId, [new(scope, "timer", null, NodeValue.FromObject(selected))], timeout.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Outcome);
        await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
        Assert.Equal(owner.InstanceId, Assert.Single(assignments.Read("initial", "timer")!.Peers).InstanceId);
        Assert.Empty(sources.AutomaticSourceProblems);

        if (changeSelection)
        {
            NodeDefinition updated = definition.Nodes[0] with { Settings = NodeSettings.Schema("""{"mode":"selected","hostIds":["host-b"]}""") };
            CompiledWorkflow changed = Assert.IsType<CompiledWorkflow>(new WorkflowCompiler(registry).Compile(definition with { Nodes = [updated, definition.Nodes[1]] }).Workflow);
            await sources.ApplyAsync(changed, timeout.Token).ConfigureAwait(true);
            await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
            await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
            Assert.Empty(sources.AutomaticSourceProblems);
            Assert.Null(assignments.Read("initial", "timer"));
            clock.Advance(TimeSpan.FromSeconds(1));
            await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
            await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
            Assert.Equal("source.assignmentPending", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
            return;
        }

        // いったん確認済みの担当を失った場合は、初回配信待ちには戻しません。
        DurableReceipt removed = await store.ApplyBatchAsync(Guid.NewGuid(), [new(scope, "timer", Assert.Single(saved.Entries).Version, null)], timeout.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, removed.Outcome);
        await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
        Assert.Equal("source.assignmentPending", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);

        // 同じ Peer ID でも再起動前の担当では現在の待ち受けを開始できません。
        PeerInfo previous = owner with { PeerId = "b", HostId = "host-b", InstanceId = Guid.NewGuid() };
        SourcePcAssignment stale = selected with { OperationId = Guid.NewGuid(), Targets = [previous], Decision = new(clock.GetUtcNow(), [previous.HostId], []) };
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(stale.OperationId, [new(scope, "timer", Assert.Single(removed.Entries).Version, NodeValue.FromObject(stale))], timeout.Token).ConfigureAwait(true)).Outcome);
        await assignments.RefreshAsync(timeout.Token).ConfigureAwait(true);
        await sources.UpdateAutomaticSourceProblemsAsync(assignments.Checks, timeout.Token).ConfigureAwait(true);
        Assert.Equal("source.assignmentStale", Assert.Single(sources.AutomaticSourceProblems).ReasonCode);
    }

    /// <summary>実参加・離脱と旧形式の利用不可記録を経て、利用可能な担当だけを保存します。</summary>
    /// <returns>未配置時の保存抑制、復帰後の担当と安定した再読です。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task UnavailableSelectionIsNotPersistedAndLegacyFailureIsReplaced(bool legacyFailure, bool includeLocal)
        => VerifyReassignmentAsync(legacyFailure, includeLocal, false);

    /// <summary>復帰直後の共有保存を相手が拒否しても、再試行時に新しい実体を担当に選べます。</summary>
    /// <returns>未登録・旧形式の失敗記録・一部だけ選択済みの各状態からの復帰を確認します。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task ReturningPeerIsAssignedAfterAnInitialSaveFailureAsync(bool legacyFailure, bool includeLocal)
        => VerifyReassignmentAsync(legacyFailure, includeLocal, true);

    /// <summary>復帰の準備に時間がかかっても、保存拒否を解除した後に再試行できます。</summary>
    /// <returns>従来の共通期限を過ぎた時点での再割り当てを確認します。</returns>
    [Fact]
    public Task SlowPreparationDoesNotConsumeTheRetryWindowAsync()
        => VerifyReassignmentAsync(false, true, true, new IterationTestClock());

    /// <summary>初回に続いて再試行も拒否された場合、担当が確定したとはみなしません。</summary>
    /// <returns>確認期限の到達と、両方の保存先での旧版維持を検証します。</returns>
    [Fact]
    public Task PersistentRefusalDoesNotConfirmAnAssignmentAsync()
        => VerifyReassignmentAsync(false, true, true, keepRejecting: true);

    /// <summary>担当候補の離脱から同じ Peer ID の別実体が復帰するまでを実通信で検証します。</summary>
    /// <returns>割り当ての保存と再確認の完了です。</returns>
    private async Task VerifyReassignmentAsync(bool legacyFailure, bool includeLocal, bool rejectFirstSave, IterationTestClock? slowSetup = null, bool keepRejecting = false)
    {
        string root = Path.Combine(Path.GetTempPath(), "contents-source-availability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string clusterId = Guid.NewGuid().ToString("N");
            int port = LargeSynchronizationTests.Port();
            SqliteRepository repository = new(Path.Combine(root, "a.db"));
            SqliteRepository remoteRepository = new(Path.Combine(root, "b.db"));
            PeerCluster first = Peer(repository, root, clusterId, "a", port, true);
            await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
            using ReassignmentWindow window = new(output, slowSetup ?? TimeProvider.System);
            window.Begin("startup", ReassignmentWindow.Preparation);
            await first.StartAsync(window.Token).ConfigureAwait(true);
            PeerCluster remote = Peer(remoteRepository, root, clusterId, "b", port, false, priority: 90);
            await using (remote.ConfigureAwait(true))
            {
                await remote.StartAsync(window.Token).ConfigureAwait(true);
                await WaitForMembershipAsync(first, remote, EPeerStatus.Ready, window.Token).ConfigureAwait(true);
            }

            window.Begin("departure", ReassignmentWindow.Preparation);
            await WaitForMembershipAsync(first, remote, EPeerStatus.Unavailable, window.Token).ConfigureAwait(true);
            NodeRegistry registry = new([new PcSelectionNode(), new ScheduleNode()]);
            WorkflowEngine engine = new(registry, first, first);
            SourceSupervisor sources = new(registry, first, engine, new(first));
            await using ConfiguredAsyncDisposable sourceLifetime = sources.ConfigureAwait(true);
            WorkflowDefinition definition = new("availability", "Source availability", [
                new("pc", PcSelectionPorts.SelectNode, NodeSettings.Schema("""{"mode":"selected","hostIds":["host-b"]}""")),
                new("timer", "scheduling.timer", NodeSettings.Schema("""{"mode":"once","at":"2099-01-01T00:00:00Z"}""")),
            ], [new("pc", "value", "timer", PcSelectionPorts.Execution)], Enabled: true);
            if (includeLocal)
            {
                definition = definition with { Nodes = [definition.Nodes[0] with { Settings = NodeSettings.Schema("""{"mode":"selected","hostIds":["host-a","host-b"]}""") },
                    definition.Nodes[1] with { PcExecution = EPcExecutionMode.All }] };
            }
            CompilationResult compiled = new WorkflowCompiler(registry).Compile(definition);
            Assert.Empty(compiled.Issues);
            CompiledWorkflow plan = Assert.IsType<CompiledWorkflow>(compiled.Workflow);
            await sources.ApplyAsync(plan, window.Token).ConfigureAwait(true);
            SourcePcAssignments assignments = new(first, repository, sources, registry, static () => new Dictionary<string, ResourceSample>(StringComparer.Ordinal));
            string scope = SourcePcAssignments.ScopePrefix + definition.Id;
            await assignments.RefreshAsync(window.Token).ConfigureAwait(true);
            DurableEntry? baseline = await repository.ReadAsync(scope, "timer", window.Token).ConfigureAwait(true);
            if (includeLocal)
            {
                DurableEntry partial = Assert.IsType<DurableEntry>(baseline);
                SourcePcAssignment assignedPartial = partial.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
                Assert.Equal(first.LocalInstanceId, Assert.Single(assignedPartial.Targets).InstanceId);
            }
            else
            {
                Assert.Null(baseline);
            }
            window.Record($"initial assignment checked includeLocal={includeLocal} legacyFailure={legacyFailure}");
            window.Begin("rejoin", ReassignmentWindow.Preparation);
            PeerCluster returned = Peer(remoteRepository, root, clusterId, "b", port, false, priority: 90);
            await using ConfiguredAsyncDisposable returnedLifetime = returned.ConfigureAwait(true);
            await returned.StartAsync(window.Token).ConfigureAwait(true);
            IReadOnlyList<PeerInfo> participants = await WaitForMembershipAsync(first, returned, EPeerStatus.Ready, window.Token).ConfigureAwait(true);
            window.Record(Describe(first, returned));
            if (legacyFailure)
            {
                PeerInfo[] members = participants.Where(peer => PeerStatusRules.CanParticipate(peer.Status)).ToArray();
                TargetResolution choice = new PcSelectionResolver(members, new Dictionary<string, ResourceSample>(StringComparer.Ordinal), DateTimeOffset.UtcNow, first.LocalInstanceId)
                    .Resolve(plan.PcSelections!["timer"], EPcExecutionMode.One);
                SourcePcAssignment failed = new(Guid.NewGuid(), definition.Id, "timer", plan.PcSelectionRevisions!["timer"],
                    choice.Peers.Select(peer => peer with { Status = EPeerStatus.Unavailable, ReadySince = null }).ToArray(),
                    choice.Selection! with { CandidateProblems = new Dictionary<string, string>(StringComparer.Ordinal) { ["host-b"] = "selection.pcUnavailable" } }, members);
                DurableReceipt saved = await first.ReplicateFixedAsync(failed.OperationId, [new(scope, "timer", baseline?.Version, NodeValue.FromObject(failed))], members, window.Token).ConfigureAwait(true);
                Assert.Equal(EOutcome.Succeeded, saved.Outcome);
                baseline = Assert.IsType<DurableEntry>(await repository.ReadAsync(scope, "timer", window.Token).ConfigureAwait(true));
                Assert.Equal(failed.OperationId.ToString("N"), baseline.Version);
            }
            if (rejectFirstSave)
            {
                // 単独復旧した B は Ready のまま、離脱中に A が保存した担当を取り込みます。
                // 先に予約すると、版の不一致で拒否されたのか、予約による拒否なのか区別できません。
                if (baseline is not null)
                {
                    window.Record($"waiting for baseline={baseline.Version}");
                    await ManualSafetyFixture.WaitForTransferAsync(first, returned, remoteRepository, (scope, "timer", baseline.Version),
                        ReassignmentWindow.Preparation, window.Token).ConfigureAwait(true);
                }

                // 製品の再試行や通信の時計は進めず、試験の準備期限だけを残り 1 ms にします。
                slowSetup?.Advance((int)ReassignmentWindow.Preparation.TotalMilliseconds - 1);
                await RejectFirstSaveAsync(assignments, scope, baseline, repository, remoteRepository, window).ConfigureAwait(true);
            }
            if (keepRejecting)
            {
                window.Begin("persistent refusal", ReassignmentWindow.Confirmation);
                await VerifyPersistentRefusalAsync(assignments, scope, baseline, first, returned, repository, remoteRepository, window).ConfigureAwait(true);
                return;
            }

            // 予約を解除した時点から、再試行と両方の Peer での確定を待ちます。
            window.Begin("confirmation", ReassignmentWindow.Confirmation);
            slowSetup?.Advance(1);
            DurableEntry ready = await WaitForAssignmentAsync(assignments, scope, first, returned, repository, remoteRepository, window, window.Token).ConfigureAwait(true);
            SourcePcAssignment assigned = ready.Value!.Json.Deserialize<SourcePcAssignment>(ContractJson.Options)!;
            string remotePeer = "b";
            Assert.Equal(returned.LocalInstanceId, Assert.Single(assigned.Targets, peer => string.Equals(peer.PeerId, remotePeer, StringComparison.Ordinal)).InstanceId);
            Assert.Equal(includeLocal ? 2
                                      : 1, assigned.Targets.Count);
            if (includeLocal)
            {
                Assert.Contains(assigned.Targets, peer => peer.InstanceId == first.LocalInstanceId);
            }
            Assert.All(assigned.Targets, peer => Assert.True(PeerStatusRules.CanParticipate(peer.Status)));
            Assert.Empty(assigned.Decision.CandidateProblems ?? new Dictionary<string, string>(StringComparer.Ordinal));

            // 同じ割り当ての確認だけで新たな共有操作を発行しないことを、保存された操作 ID でも確認します。
            string[] confirmed = await ReadOperationKeysAsync(repository, window.Token).ConfigureAwait(true);
            await assignments.RefreshAsync(window.Token).ConfigureAwait(true);
            Assert.Equal(confirmed, await ReadOperationKeysAsync(repository, window.Token).ConfigureAwait(true));
            Assert.Equal(ready.Version, (await repository.ReadAsync(scope, "timer", window.Token).ConfigureAwait(true))?.Version);
            Assert.Equal(ready.Version, (await remoteRepository.ReadAsync(scope, "timer", window.Token).ConfigureAwait(true))?.Version);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>同じPC識別子と異なる起動実体を実UDPへ接続します。</summary>
    /// <returns>短い生存期限を使う試験Peerです。</returns>
    private static PeerCluster Peer(SqliteRepository repository, string root, string cluster, string peer, int port, bool initialize, int priority = 100) => new(
        new ClusterOptions(cluster, peer, "host-" + peer, "127.0.0.1", "127.255.255.255", port, priority, initialize, root)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(50), PeerTimeout = TimeSpan.FromMilliseconds(500), RequestTimeout = ReassignmentWindow.RequestTimeout,
        }, repository) { ReadinessCheck = _ => ValueTask.FromResult(true) };

    /// <summary>参加時は両側で実体と Coordinator の一致を、停止時は残った側で元の実体の離脱を確認します。</summary>
    /// <returns>担当を決定できる状態で、最初の Peer が確認した参加者の一覧です。</returns>
    private async Task<IReadOnlyList<PeerInfo>> WaitForMembershipAsync(PeerCluster first, PeerCluster second, EPeerStatus expected, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<PeerInfo> members;
            while (!MembershipMatches(first, second, expected, out members))
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(true);
            }
            return members;
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {
                output.WriteLine($"expected={expected} {Describe(first, second)}");
            }
        }
    }

    /// <summary>停止前の同名 Peer を、新しい実体として数えないようにします。</summary>
    /// <returns>両側の参加情報が試験の前提を満たすかどうかです。</returns>
    private static bool MembershipMatches(PeerCluster first, PeerCluster second, EPeerStatus expected, out IReadOnlyList<PeerInfo> members)
    {
        bool Observed(PeerCluster observer, IReadOnlyList<PeerInfo> peers)
        {
            return string.Equals(observer.CoordinatorId, first.LocalPeerId, StringComparison.Ordinal)
                && peers.Count == 2
                && peers.Any(peer => peer.InstanceId == first.LocalInstanceId && peer.Status == EPeerStatus.Ready)
                && peers.Any(peer => peer.InstanceId == second.LocalInstanceId && peer.Status == expected);
        }
        members = first.GetPeers();
        return Observed(first, members) && (expected == EPeerStatus.Unavailable || Observed(second, second.GetPeers()));
    }

    /// <summary>復帰直後の共有保存に失敗しても、Core と同じ周期で担当を確認します。再試行の間隔は製品側で判定します。</summary>
    /// <returns>新しい実体を含み、両方の保存先で同じ版を確認できた担当です。</returns>
    private static async Task<DurableEntry> WaitForAssignmentAsync(SourcePcAssignments assignments, string scope, PeerCluster first, PeerCluster returned,
        SqliteRepository repository, SqliteRepository remoteRepository, ReassignmentWindow window, CancellationToken cancellationToken,
        IterationTestClock? refusalClock = null){
        const string format = "N";
        using PeriodicTimer timer = new(ReassignmentWindow.Poll);
        DurableEntry? local = null, remote = null;
        string step = "refresh";
        try
        {
            do
            {
                step = "refresh";
                await assignments.RefreshAsync(cancellationToken).ConfigureAwait(true);
                step = "read local";
                local = await repository.ReadAsync(scope, "timer", cancellationToken).ConfigureAwait(true);
                step = "read remote";
                remote = await remoteRepository.ReadAsync(scope, "timer", cancellationToken).ConfigureAwait(true);
                SourceAssignmentCheck check = assignments.Checks.SingleOrDefault();
                if (check is { ReasonCode: null, Assignment: { } current } && MembershipMatches(first, returned, EPeerStatus.Ready, out _)
                    && current.Targets.Any(peer => peer.InstanceId == returned.LocalInstanceId)
                    && local?.Value is not null && remote?.Value is not null
                    && string.Equals(local.Version, current.OperationId.ToString(format), StringComparison.Ordinal)
                    && string.Equals(local.Version, remote.Version, StringComparison.Ordinal))
                {
                    Assert.Equal(ContractJson.Hash(local.Value), ContractJson.Hash(remote.Value));
                    window.Record($"confirmed operation={current.OperationId:N} versions={local.Version}/{remote.Version}");
                    return local;
                }
                step = "inspect saved operations";
                await window.ObserveOperationsAsync(repository, cancellationToken).ConfigureAwait(true);

                // 負荷の高い環境でも再試行の前に期限切れとならないよう、実際に再度拒否されてから確認期限を進めます。
                if (2 <= window.Refusals)
                {
                    refusalClock?.Advance((int)ReassignmentWindow.Confirmation.TotalMilliseconds);
                }
                step = "wait for next poll";
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true));
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {
                string reasons = string.Join(", ", assignments.Checks.Select(check => check.ReasonCode ?? $"confirmed:{check.Assignment?.OperationId:N}"));
                window.Record($"step={step} {Describe(first, returned)} versions={local?.Version}/{remote?.Version} checks={reasons}");
            }
        }
        throw new InvalidOperationException("担当を確認する前に巡回が終了しました。");
    }

    /// <summary>保存を拒否する前後で、両側の担当を同じ確定版と比較します。未登録なら両側とも未登録のままです。</summary>
    /// <returns>対象キーの版と本文の検証です。</returns>
    private static async Task AssertBaselineAsync(string scope, DurableEntry? baseline, SqliteRepository repository, SqliteRepository remoteRepository, CancellationToken cancellationToken)
    {
        foreach (SqliteRepository store in new[] { repository, remoteRepository })
        {
            DurableEntry? observed = await store.ReadAsync(scope, "timer", cancellationToken).ConfigureAwait(true);
            Assert.Equal(baseline?.Version, observed?.Version);
            if (baseline is not null)
            {
                Assert.Equal(ContractJson.Hash(baseline.Value), ContractJson.Hash(observed!.Value));
            }
        }
    }

    /// <summary>保存元と復帰先で同じ版を確認してから、復帰先で担当の変更を拒否させます。</summary>
    /// <returns>後で解除するための予約 ID です。</returns>
    private static async Task<Guid> ReserveAsync(string scope, DurableEntry? baseline, SqliteRepository repository, SqliteRepository remoteRepository, CancellationToken cancellationToken)
    {
        await AssertBaselineAsync(scope, baseline, repository, remoteRepository, cancellationToken).ConfigureAwait(true);
        Guid reservation = Guid.NewGuid();
        DurableReceipt held = await remoteRepository.PrepareAsync(reservation, [new(scope, "timer", baseline?.Version, null)], cancellationToken).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, held.Outcome);
        return reservation;
    }

    /// <summary>復帰直後の初回だけ、相手が担当の変更を受け付けられない状態を作ります。</summary>
    /// <returns>保存失敗時に従来の版を維持し、新しい担当を確定扱いしないことを確認します。</returns>
    private static async Task RejectFirstSaveAsync(SourcePcAssignments assignments, string scope, DurableEntry? baseline, SqliteRepository repository, SqliteRepository remoteRepository, ReassignmentWindow window)
    {
        CancellationToken cancellationToken = window.Token;
        Guid reservation = await ReserveAsync(scope, baseline, repository, remoteRepository, cancellationToken).ConfigureAwait(true);
        try
        {
            await assignments.RefreshAsync(cancellationToken).ConfigureAwait(true);
            Assert.Equal("source.assignmentSaveFailed", Assert.Single(assignments.Checks).ReasonCode);
            window.Record($"source.assignmentSaveFailed reservation={reservation:N} baseline={baseline?.Version ?? "missing"}");
            await window.ObserveOperationsAsync(repository, cancellationToken).ConfigureAwait(true);
            Assert.Equal(1, window.Refusals);
            Assert.Null(assignments.Read("availability", "timer"));
            await AssertBaselineAsync(scope, baseline, repository, remoteRepository, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await ReleaseAsync(remoteRepository, scope, reservation).ConfigureAwait(true);
            window.Record($"released reservation={reservation:N}");
        }
    }

    /// <summary>復帰した Peer の担当をもう一度予約し、再試行でも競合する状態を作ります。</summary>
    /// <returns>確認期限に達しても、拒否された担当を採用せずに旧版を維持します。</returns>
    private static async Task VerifyPersistentRefusalAsync(SourcePcAssignments assignments, string scope, DurableEntry? baseline, PeerCluster first, PeerCluster returned,
        SqliteRepository repository, SqliteRepository remoteRepository, ReassignmentWindow window){
        CancellationToken cancellationToken = window.Token;
        Guid reservation = await ReserveAsync(scope, baseline, repository, remoteRepository, cancellationToken).ConfigureAwait(true);
        try
        {
            IterationTestClock clock = new();
            using CancellationTokenSource deadline = new(ReassignmentWindow.Confirmation, clock);
            using CancellationTokenSource retry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WaitForAssignmentAsync(assignments, scope, first, returned, repository, remoteRepository, window, retry.Token, clock)).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(deadline.IsCancellationRequested);
            Assert.Equal(2, window.Refusals);
            Assert.Equal("source.assignmentSaveFailed", Assert.Single(assignments.Checks).ReasonCode);
            Assert.Null(assignments.Read("availability", "timer"));
            await AssertBaselineAsync(scope, baseline, repository, remoteRepository, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            await ReleaseAsync(remoteRepository, scope, reservation).ConfigureAwait(true);
        }
    }

    /// <summary>試験用の予約を取り消し、保存先が新しい操作を受け付けられる状態に戻ったことを確認します。</summary>
    /// <returns>期限が切れた試験でも予約を残さないための後始末です。</returns>
    private static async Task ReleaseAsync(SqliteRepository repository, string scope, Guid reservation)
    {
        DurableReceipt released = await repository.AbortPreparedAsync(reservation, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal("Persistence.Aborted", released.Reason);
        Assert.False(await repository.HasPendingWriteAsync(scope, "timer", CancellationToken.None).ConfigureAwait(true));
    }

    /// <summary>担当を再確認する前後で、保存済みの操作を比較します。</summary>
    /// <returns>列挙順に依存しない操作 ID の一覧です。</returns>
    private static async Task<string[]> ReadOperationKeysAsync(SqliteRepository repository, CancellationToken cancellationToken)
    {
        IReadOnlyList<DurableEntry> entries = await repository.ListAsync("cluster:operations", cancellationToken).ConfigureAwait(true);
        return entries.Select(entry => entry.Key).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>タイムアウト時に、どちらの Peer で参加情報が揃わなかったかを記録します。</summary>
    /// <returns>各実体から見た Coordinator と参加状態です。</returns>
    private static string Describe(PeerCluster first, PeerCluster second)
        => JsonSerializer.Serialize(new[] { first, second }.Select(peer => new
        {
            peer.LocalPeerId, peer.LocalInstanceId, peer.CoordinatorId,
            Peers = peer.GetPeers().Select(item => new { item.PeerId, item.InstanceId, item.Status }),
        }), ContractJson.Options);
}
