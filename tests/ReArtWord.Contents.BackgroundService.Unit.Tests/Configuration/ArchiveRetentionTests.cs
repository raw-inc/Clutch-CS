using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Archives;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Archives;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Configuration;

/// <summary>一括取り込みの元の取引を、履歴保守を挟んで実際の保護行と照合します。</summary>
public sealed class ArchiveRetentionTests
{
    /// <summary>反映前・反映後・解除後を、同じ設定内容のまま区別します。</summary>
    /// <returns>保護が残らず、通常の編集を再開できることを確認します。</returns>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task RecoverOnlyTheInterruptedStageAsync(bool sqlite, bool commit, bool released)
    {
        ArchiveTestEnvironment fixture = new(sqlite);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ArchiveImportPlan plan = await PrepareAsync(fixture).ConfigureAwait(true);
        using DerivedIdentityScope identity = new(plan.IdentityFormat);
        Guid id = plan.Preview.OperationId;
        SnapshotEditProtection protection = new(fixture.Repository, fixture.Cluster);
        Assert.Equal(EOutcome.Succeeded, (await protection.AcquireAsync(id, ArchiveProtection.Desired(plan)).ConfigureAwait(true)).Outcome);
        string stage = "protecting";
        ArchiveStepResult[]? steps = null;
        if (commit)
        {
            await CommitAsync(fixture, plan).ConfigureAwait(true);
            stage = "applying";
        }
        if (released)
        {
            stage = "releasing";
            steps = [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Succeeded)];
            Assert.Equal(EOutcome.Succeeded, (await protection.ReleaseAsync(id).ConfigureAwait(true)).Outcome);
        }
        ArchiveWorkspace workspace = new(Path.Combine(fixture.Root, "cluster-archives"));
        await workspace.WriteAsync(id, "result.json", new ArchiveOperationResult(id, stage, false, EOutcome.Unknown, Steps: steps)).ConfigureAwait(true);
        await RetireAsync(fixture.Repository).ConfigureAwait(true);
        Assert.Null(await fixture.Repository.ReadAsync("cluster:operations", WorkflowStore.PhaseId(id, "edit-lock").ToString("N")).ConfigureAwait(true));
        string? version = (await fixture.Repository.ReadAsync("workflows", "demo").ConfigureAwait(true))?.Version;
        ArchiveOperationResult result = await fixture.Archives.ReconcileAsync(id).ConfigureAwait(true);
        Assert.Equal(commit ? EOutcome.Succeeded
                            : EOutcome.NotExecuted, result.Outcome);
        Assert.Empty(await protection.ReadAsync().ConfigureAwait(true));
        Assert.Equal(version, (await fixture.Repository.ReadAsync("workflows", "demo").ConfigureAwait(true))?.Version);
        Assert.Equal(result.Outcome, (await fixture.Archives.ReconcileAsync(id).ConfigureAwait(true)).Outcome);
        string? revision = (await fixture.Workflows.GetAsync("demo").ConfigureAwait(true))?.Revision;
        Assert.Equal(EOutcome.Succeeded, (await fixture.Workflows.SaveAsync(new(Guid.NewGuid(), ArchiveTestEnvironment.Definition("demo", 2), revision)).ConfigureAwait(true)).Shared.Outcome);
    }

    /// <summary>元の参加先の 1 台だけで保護を確認できても、ほかの参加先の確認が済むまでは解除しません。</summary>
    /// <returns>操作履歴を整理した後に、2 台の保護の所有者と範囲を再確認して解除します。</returns>
    [Fact]
    public async Task ReconcileRequiresProofFromEveryOriginalPeerAsync()
    {
        ArchiveTestEnvironment fixture = new(true);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ArchiveImportPlan plan = await PrepareAsync(fixture).ConfigureAwait(true);
        using DerivedIdentityScope identity = new(plan.IdentityFormat);
        string root = Path.Combine(fixture.Root, "second");
        SqliteRepository repository = new(Path.Combine(root, "state.db"));
        PeerCluster remote = new(new(fixture.Cluster.LocalClusterId, "two", "other", "127.0.0.1", "127.255.255.255", fixture.Port, 1, false, root), repository)
        {
            ReadinessCheck = _ => ValueTask.FromResult(true),
        };

        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable remoteLifetime = remote.ConfigureAwait(true);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(1));
        await remote.StartAsync(deadline.Token).ConfigureAwait(true);
        while (fixture.Cluster.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2 || remote.GetPeers().Count(peer => peer.Status == EPeerStatus.Ready) != 2)
        {
            await Task.Delay(20, deadline.Token).ConfigureAwait(true);
        }

        Guid id = plan.Preview.OperationId;
        plan = plan with { Members = fixture.Cluster.GetPeers().ToArray() };
        ArchiveWorkspace workspace = new(Path.Combine(fixture.Root, "cluster-archives"));
        await workspace.WriteAsync(id, "plan.json", plan).ConfigureAwait(true);
        SnapshotEditProtection localProtection = new(fixture.Repository, fixture.Cluster), remoteProtection = new(repository, remote);
        Assert.Equal(EOutcome.Succeeded, (await localProtection.AcquireAsync(id, ArchiveProtection.Desired(plan)).ConfigureAwait(true)).Outcome);
        await workspace.WriteAsync(id, "result.json", new ArchiveOperationResult(id, "protecting", false, EOutcome.Unknown)).ConfigureAwait(true);
        await RetireAsync(fixture.Repository).ConfigureAwait(true);
        await RetireAsync(repository).ConfigureAwait(true);

        // 先方が照会に未対応の間は、手元の情報だけを使って保護を外さないことを確認します。
        ArchiveOperationResult pending = await fixture.Archives.ReconcileAsync(id, deadline.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, pending.Outcome);
        Assert.Equal("Archive.ProtectionUnconfirmed", pending.Reason);
        Assert.Equal(2, (await localProtection.ReadAsync().ConfigureAwait(true)).Count);
        Assert.Equal(2, (await remoteProtection.ReadAsync().ConfigureAwait(true)).Count);
        ArchiveProtection proof = new(repository, remote);
        remote.RegisterInspection(ArchiveProtection.Inspection, proof.InspectAsync);
        ArchiveOperationResult result = await fixture.Archives.ReconcileAsync(id, deadline.Token).ConfigureAwait(true);
        Assert.Equal(EOutcome.NotExecuted, result.Outcome);
        Assert.Equal("Archive.StoppedBeforeApply", result.Reason);
        Assert.Empty(await localProtection.ReadAsync().ConfigureAwait(true));
        Assert.Empty(await remoteProtection.ReadAsync().ConfigureAwait(true));
    }

    /// <summary>内容の一致や別の取り込みの保護だけでは、指定した操作の反映を証明できません。</summary>
    /// <returns>照合できない履歴に対して保護を外さず、別操作の所有権も変更しないことを確認します。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchingSettingsDoNotProveCommitAsync(bool foreign)
    {
        ArchiveTestEnvironment fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ArchiveImportPlan plan = await PrepareAsync(fixture).ConfigureAwait(true);
        using DerivedIdentityScope identity = new(plan.IdentityFormat);
        Guid id = plan.Preview.OperationId;
        Guid owner = foreign ? Guid.NewGuid()
                             : id;
        SnapshotEditProtection protection = new(fixture.Repository, fixture.Cluster);
        SnapshotEditLock[] locks = ArchiveProtection.Desired(plan).Select(item => item with { OperationId = owner }).ToArray();
        Assert.Equal(EOutcome.Succeeded, (await protection.AcquireAsync(owner, locks).ConfigureAwait(true)).Outcome);
        ArchiveWorkspace workspace = new(Path.Combine(fixture.Root, "cluster-archives"));
        await workspace.WriteAsync(id, "result.json", new ArchiveOperationResult(id, "applying", false, EOutcome.Unknown)).ConfigureAwait(true);
        await RetireAsync(fixture.Repository).ConfigureAwait(true);
        ArchiveOperationResult result = await fixture.Archives.ReconcileAsync(id).ConfigureAwait(true);
        Assert.Equal(EOutcome.Unknown, result.Outcome);
        Assert.Equal("Archive.ConfigurationUnconfirmed", result.Reason);
        Assert.Equal(2, (await protection.ReadAsync().ConfigureAwait(true)).Count);
        Assert.All(await protection.ReadAsync().ConfigureAwait(true), item => Assert.Equal(owner, item.OperationId));
    }

    /// <summary>ログの途中で中断した場合、設定の成功とログの未確認を分け、アーカイブを再投入しません。</summary>
    /// <returns>再照会を繰り返しても後続の保護を解放しないことを確認します。</returns>
    [Fact]
    public async Task MissingLogOutcomeDoesNotReplayOrReleaseLaterWorkAsync()
    {
        ArchiveTestEnvironment fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(true);
        ArchiveImportPlan plan = await PrepareAsync(fixture, true).ConfigureAwait(true);
        Guid id = plan.Preview.OperationId;
        ArchiveWorkspace workspace = new(Path.Combine(fixture.Root, "cluster-archives"));
        ArchiveStepResult[] steps = [new("configuration", EOutcome.Succeeded), new("activation", EOutcome.Succeeded), new("logs", EOutcome.Unknown)];
        await workspace.WriteAsync(id, "result.json", new ArchiveOperationResult(id, "logs", false, EOutcome.Unknown, Steps: steps)).ConfigureAwait(true);
        SnapshotEditProtection protection = new(fixture.Repository, fixture.Cluster);
        Guid owner = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await protection.AcquireAsync(owner, [new(owner, ClusterConfigurationStore.Id, null, true)]).ConfigureAwait(true)).Outcome);
        await RetireAsync(fixture.Repository).ConfigureAwait(true);
        for (int pass = 0; pass < 2; pass++)
        {
            ArchiveOperationResult result = await fixture.Archives.ReconcileAsync(id).ConfigureAwait(true);
            Assert.Equal(EOutcome.Unknown, result.Outcome);
            Assert.Equal("Archive.LogRestoreUnconfirmed", result.Reason);
            Assert.Equal(steps, result.Steps);
            Assert.Equal(owner, Assert.Single(await protection.ReadAsync().ConfigureAwait(true)).OperationId);
        }
    }

    /// <summary>取り込み前と同じ内容を指定して、値の比較だけでは反映を識別できない状況を作ります。</summary>
    /// <returns>開始済みの操作に対応する取り込み計画です。</returns>
    private static async Task<ArchiveImportPlan> PrepareAsync(ArchiveTestEnvironment fixture, bool logs = false)
    {
        await fixture.StartAsync().ConfigureAwait(true);
        await fixture.Workflows.SaveAsync(new(Guid.NewGuid(), ArchiveTestEnvironment.Definition("demo", 1), null)).ConfigureAwait(true);
        ClusterArchiveState state = new(fixture.Cluster, fixture.Workflows, fixture.Common);
        ClusterArchiveConfiguration before = await state.CaptureAsync().ConfigureAwait(true);
        Guid id = Guid.NewGuid();
        ArchiveImportPreview preview = new(id, "confirmation", EArchiveImportMode.Replace, "source", "one", DateTimeOffset.UtcNow, [], ["demo"], [], 0);
        ArchiveImportPlan plan = new(preview, new(id, 1, new string('A', 64)), before, before with { IncludesLogs = logs }, fixture.Cluster.GetPeers().ToArray())
        {
            IdentityFormat = EDerivedIdFormat.Uuid8,
        };

        ArchiveWorkspace workspace = new(Path.Combine(fixture.Root, "cluster-archives"));
        await workspace.WriteAsync(id, "plan.json", plan).ConfigureAwait(true);
        await workspace.WriteAsync(id, "import-request.json", new ArchiveImportRequest(id, preview.Confirmation)).ConfigureAwait(true);
        workspace.Claim(id);
        return plan;
    }

    /// <summary>実際の取り込みと同じ保護条件で保存します。</summary>
    /// <returns>元の参加先への複製完了です。</returns>
    private static async Task CommitAsync(ArchiveTestEnvironment fixture, ArchiveImportPlan plan)
    {
        Guid id = plan.Preview.OperationId;
        IReadOnlyList<DurableMutation> changes = await new ClusterArchiveMutations(fixture.Repository, fixture.Cluster)
            .CreateAsync(id, plan.Before, plan.Incoming, plan.Preview.Mode).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, (await fixture.Cluster.ReplicateFixedAsync(WorkflowStore.PhaseId(id, "archive.commit"), changes, plan.Members).ConfigureAwait(true)).Outcome);
    }

    /// <summary>OS の時計は変えず、保存直後、圧縮後、保持期限後の順に保守を行います。</summary>
    /// <returns>通常の保持期間を超えた保存先です。</returns>
    private static async Task RetireAsync(IDurableRepository repository, int offset = 0)
    {
        using HistoryArchiveService archive = new(repository);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset now = DateTimeOffset.UtcNow.AddDays(offset);
        foreach (int days in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, now.AddDays(days)).ConfigureAwait(true);
            }
        }
    }
}
