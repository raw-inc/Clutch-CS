using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Recovery;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>設定履歴は現在版と区別し、通常取込みと段階同期の両方で同じ保持範囲に収めます。</summary>
public sealed class StagedConfigurationHistoryTests
{
    private const string Workflow = "workflow.history:editor";
    private const string Common = "cluster.operational.history";
    private const string Revision = "past";

    /// <summary>整理済みの A から B が保持境界を受け取ると、B の旧版は背景転送の候補になります。</summary>
    /// <returns>全体取込みで復活しない旧版を、段階同期でも再登録しないことの確認です。</returns>
    [Theory]
    [InlineData(Workflow)]
    [InlineData(Common)]
    public async Task SharingTheRetentionBoundaryDoesNotRestoreAnExpiredRevisionAsync(string scope)
    {
        using MediaTestFiles sourceFiles = new();
        using MediaTestFiles targetFiles = new();
        IDurableRepository source = await RepositoryFactory.CreateAsync(sourceFiles.Root, "b", new());
        IDurableRepository target = await RepositoryFactory.CreateAsync(targetFiles.Root, "a", new());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await WriteAsync(source, scope, now.AddDays(-32));
        RepositorySnapshot previous = await source.ExportAsync();
        Assert.True(await target.ImportAsync(previous));
        Assert.NotNull(await target.ReadAsync(scope, Revision));
        using HistoryArchiveService archive = new(target);
        await archive.MaintainAsync(new(), new(7, 30), now);
        Assert.Null(await target.ReadAsync(scope, Revision));
        Assert.True(await target.ImportAsync(previous));
        Assert.Null(await target.ReadAsync(scope, Revision));

        // 先に A → B が完了する順序を固定し、背景取得と Ready のどちらが先になるかには依存しません。
        Assert.True(await source.ImportAsync(await target.ExportAsync()));
        RecoveryRepository outgoing = RecoveryRepository.Create(source)!, incoming = RecoveryRepository.Create(target)!;
        RepositorySnapshot snapshot = await outgoing.ReadAsync("b", now);
        Assert.Contains(snapshot.DeferredHistory!, item => string.Equals(item.Entry?.Scope, scope, StringComparison.Ordinal));
        Assert.True(await target.ImportAsync(snapshot));
        (_, IReadOnlyList<RecoveryRecord> pending) = await incoming.PendingAsync();
        await incoming.FillAsync(await outgoing.ReadBodiesAsync(pending));
        Assert.Null(await target.ReadAsync(scope, Revision));
        Assert.DoesNotContain(pending, item => string.Equals(item.Entry?.Scope, scope, StringComparison.Ordinal));
        Assert.NotNull(await source.ReadAsync(scope, Revision));
        Assert.Equal(0, (await incoming.StatusAsync()).Pending);
    }

    /// <summary>取得を依頼した後、応答を受け取る前に他の Peer から保持境界が届く場合を確認します。</summary>
    /// <returns>古い応答を待ち続けず、同じ境界上の保存版は取得できることの確認です。</returns>
    [Theory]
    [InlineData(Workflow, true)]
    [InlineData(Workflow, false)]
    [InlineData(Common, true)]
    [InlineData(Common, false)]
    public async Task CheckTheCurrentHistoryWindowWhenTheBodyArrivesAsync(string scope, bool before)
    {
        using MediaTestFiles sourceFiles = new();
        using MediaTestFiles targetFiles = new();
        IDurableRepository source = await RepositoryFactory.CreateAsync(sourceFiles.Root, "b", new());
        IDurableRepository target = await RepositoryFactory.CreateAsync(targetFiles.Root, "a", new());
        DateTimeOffset edge = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-9).ToUnixTimeSeconds());
        await WriteAsync(source, scope, before ? edge.AddTicks(-1)
                                               : edge);
        await AdvanceAsync(source, edge.AddDays(-1));
        RecoveryRepository outgoing = RecoveryRepository.Create(source)!, incoming = RecoveryRepository.Create(target)!;
        Assert.True(await target.ImportAsync(await outgoing.ReadAsync("b", DateTimeOffset.UtcNow)));
        (_, IReadOnlyList<RecoveryRecord> pending) = await incoming.PendingAsync();
        Assert.Contains(pending, item => string.Equals(item.Entry?.Scope, scope, StringComparison.Ordinal));
        IReadOnlyList<RecoveryRecordBody> bodies = await outgoing.ReadBodiesAsync(pending);
        await AdvanceAsync(target, edge);
        Assert.Equal(bodies.Count, await incoming.FillAsync(bodies));
        Assert.Equal(0, (await incoming.StatusAsync()).Pending);
        Assert.Equal(before, await target.ReadAsync(scope, Revision) is null);
    }

    /// <summary>取得元では過去の版でも、受信側が保存・反映している版なら復旧に必要です。</summary>
    /// <returns>取得前と取得途中のどちらで保護対象になっても本文を補完します。</returns>
    [Theory]
    [InlineData(Workflow, "workflows", "editor", false)]
    [InlineData(Workflow, "workflow.activation", "editor", true)]
    [InlineData(Common, "cluster.operational", "cluster-operational", false)]
    [InlineData(Common, "cluster.operational.activation", "cluster-operational", true)]
    public async Task KeepLocallyReferencedRevisionAsync(string scope, string current, string id, bool duringTransfer)
    {
        using MediaTestFiles sourceFiles = new();
        using MediaTestFiles targetFiles = new();
        IDurableRepository source = await RepositoryFactory.CreateAsync(sourceFiles.Root, "b", new());
        IDurableRepository target = await RepositoryFactory.CreateAsync(targetFiles.Root, "a", new());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await WriteAsync(source, scope, now.AddDays(-32));
        await AdvanceAsync(source, now.AddDays(-33));
        NodeValue head = scope is Common ? NodeValue.FromObject(new { Snapshot = new { Revision } })
                                         : NodeValue.FromObject(new { Revision });
        DurableMutation mutation = new(current, id, null, head);
        if (!duringTransfer)
        {
            Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(Guid.NewGuid(), [mutation])).Outcome);
            await AdvanceAsync(target, now.AddDays(-9));
        }
        RecoveryRepository outgoing = RecoveryRepository.Create(source)!, incoming = RecoveryRepository.Create(target)!;
        Assert.True(await target.ImportAsync(await outgoing.ReadAsync("b", now)));
        (_, IReadOnlyList<RecoveryRecord> pending) = await incoming.PendingAsync();
        Assert.Contains(pending, item => string.Equals(item.Entry?.Scope, scope, StringComparison.Ordinal));
        if (duringTransfer)
        {
            Assert.Equal(EOutcome.Succeeded, (await target.ApplyBatchAsync(Guid.NewGuid(), [mutation])).Outcome);
            await AdvanceAsync(target, now.AddDays(-9));
        }
        Assert.Equal(pending.Count, await incoming.FillAsync(await outgoing.ReadBodiesAsync(pending)));
        Assert.Equal(head.Json.GetRawText(), (await target.ReadAsync(current, id))!.Value!.Json.GetRawText());
        Assert.Equal((await source.ReadAsync(scope, Revision))!.Version, (await target.ReadAsync(scope, Revision))!.Version);
    }

    /// <summary>記録日時のない旧形式の存在証明は、保持範囲外と断定できません。</summary>
    /// <returns>履歴を未保存扱いにせず、正しい本文の取得を待つことの確認です。</returns>
    [Theory]
    [InlineData(Workflow)]
    [InlineData(Common)]
    public async Task MissingTimestampDoesNotDiscardTheRevisionAsync(string scope)
    {
        using MediaTestFiles sourceFiles = new();
        using MediaTestFiles targetFiles = new();
        IDurableRepository source = await RepositoryFactory.CreateAsync(sourceFiles.Root, "b", new());
        IDurableRepository target = await RepositoryFactory.CreateAsync(targetFiles.Root, "a", new());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await WriteAsync(source, scope, now.AddDays(-1));
        await AdvanceAsync(source, now.AddDays(-9));
        RecoveryRepository outgoing = RecoveryRepository.Create(source)!, incoming = RecoveryRepository.Create(target)!;
        RepositorySnapshot snapshot = await outgoing.ReadAsync("b", now);
        RecoveryRecord old = Assert.Single(snapshot.DeferredHistory!, item => item.Entry is not null) with { RecordedAt = 0 };
        Assert.True(await target.ImportAsync(snapshot with { DeferredHistory = [old] }));
        await Assert.ThrowsAsync<IOException>(() => target.ReadAsync(scope, Revision).AsTask());
        Assert.Equal(1, await incoming.FillAsync(await outgoing.ReadBodiesAsync([old])));
        Assert.NotNull(await target.ReadAsync(scope, Revision));
    }

    /// <summary>実際の保存形式に合わせ、共通設定だけは Snapshot 内の日時を使用します。</summary>
    /// <returns>他の Peer にも共有できる過去版です。</returns>
    private static async Task WriteAsync(IDurableRepository repository, string scope, DateTimeOffset saved)
    {
        var version = new { Revision, SavedAt = saved };
        NodeValue value = scope is Common ? NodeValue.FromObject(new { Snapshot = version })
                                          : NodeValue.FromObject(version);
        Assert.Equal(EOutcome.Succeeded, (await repository.ApplyBatchAsync(Guid.NewGuid(), [new(scope, Revision, null, value)]).ConfigureAwait(false)).Outcome);
    }

    /// <summary>操作 ID の失効範囲を変更せず、確定済みの設定履歴の境界だけを共有します。</summary>
    /// <returns>境界を取り込んだ状態です。</returns>
    private static async Task AdvanceAsync(IDurableRepository repository, DateTimeOffset edge)
    {
        Dictionary<ERetentionCategory, DateTimeOffset> raw = new() { [ERetentionCategory.WorkflowVersions] = edge };
        Assert.True(await repository.ImportAsync(new([], [], HistoryBoundary: new(raw, new Dictionary<ERetentionCategory, DateTimeOffset>(), default, DateTimeOffset.UtcNow))).ConfigureAwait(false));
    }
}
