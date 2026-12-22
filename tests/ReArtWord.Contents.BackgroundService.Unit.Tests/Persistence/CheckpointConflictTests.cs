using Microsoft.Data.Sqlite;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Targets;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>同期で要求した基準点を作成しても、未解消の分岐を通常の値に戻さないことを確認します。</summary>
public sealed class CheckpointConflictTests
{
    private const string Assignment = "execution:source-pcs:workflow-test";
    private const string Node = "receive";

    /// <summary>同じ PC を選んでも、保存を確認した参加者が異なれば別の担当記録です。</summary>
    /// <returns>基準点、再起動、再同期を経て全候補を指定した解消だけが成立することを確認します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestedCheckpointPreservesAssignmentsUntilResolutionAsync(bool routed)
    {
        using MediaTestFiles files = new(), other = new();
        IDurableRepository local = await OpenAsync(files.Root, routed).ConfigureAwait(true);
        IDurableRepository remote = await OpenAsync(other.Root, routed).ConfigureAwait(true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PeerInfo target = new("a", Guid.NewGuid(), "host-a", "127.0.0.1", 10001, EPeerStatus.Ready, 1, now, now);
        PeerInfo second = target with { PeerId = "b", HostId = "host-b", InstanceId = Guid.NewGuid() };
        SourcePcAssignment first = new(Guid.NewGuid(), "workflow-test", Node, ContractJson.Hash("choice"), [target], new(now, [target.HostId], []), [target]);
        SourcePcAssignment branch = first with { OperationId = Guid.NewGuid(), ConfirmedPeers = [target, second] };
        await SaveAssignmentAsync(local, first).ConfigureAwait(true);
        await SaveAssignmentAsync(remote, branch).ConfigureAwait(true);
        RepositorySnapshot incoming = WithBoundary(await remote.ExportAsync().ConfigureAwait(true), now);
        Assert.False(await local.ImportAsync(incoming).ConfigureAwait(true));
        string[] versions = [first.OperationId.ToString("N"), branch.OperationId.ToString("N")];
        await AssertAssignmentsAsync(local, versions).ConfigureAwait(true);
        string path = Path.Combine(files.Root, "state.db");
        string state = await local.GetSharedVersionAsync().ConfigureAwait(true);
        Assert.True(await RequestedAsync(local).ConfigureAwait(true));
        Assert.True(SqliteHistoryCheckpoints.Capture(path, new(), now));
        local = await OpenAsync(files.Root, routed).ConfigureAwait(true);
        Assert.False(await RequestedAsync(local).ConfigureAwait(true));
        Assert.Equal(state, await local.GetSharedVersionAsync().ConfigureAwait(true));
        await AssertAssignmentsAsync(local, versions).ConfigureAwait(true);
        Assert.False(await local.ImportAsync(incoming).ConfigureAwait(true));
        Assert.False(SqliteHistoryCheckpoints.Capture(path, new(), now));
        Assert.Single(SqliteHistoryCheckpoints.List(path));
        await AssertAssignmentsAsync(local, versions).ConfigureAwait(true);

        NodeValue choice = NodeValue.FromObject(first);
        Assert.Equal(EOutcome.Failed, (await local.ResolveConflictAsync(Guid.NewGuid(), Assignment, Node, [versions[0]], choice).ConfigureAwait(true)).Outcome);
        Guid resolution = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await local.ResolveConflictAsync(resolution, Assignment, Node, versions, choice).ConfigureAwait(true)).Outcome);
        Assert.Empty(await local.GetConflictsAsync(Assignment).ConfigureAwait(true));
        Assert.True(await local.ImportAsync(incoming).ConfigureAwait(true));
        Assert.True(await remote.ImportAsync(await local.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        Assert.Equal(resolution.ToString("N"), (await remote.ReadAsync(Assignment, Node).ConfigureAwait(true))!.Version);
    }

    /// <summary>別のキーの取込みで作る基準点は、取込み前からある競合や未確定の予約に影響しません。</summary>
    /// <returns>通常保守と要求付き保守の前後で、各候補の版と内容を照合します。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedImportPreservesEveryConflictAndPendingWriteAsync(bool json)
    {
        using MediaTestFiles files = new();
        IDurableRepository local = json ? new JsonFileRepository(Path.Combine(files.Root, "state.json"))
                                        : new SqliteRepository(Path.Combine(files.Root, "state.db"));
        SqliteRepository remote = new(Path.Combine(files.Root, "remote.db"));
        string[] scopes = [Assignment, "state:cluster", "workflow:test", "workflows", "workflow.activation",
            "execution:schedules:test", "cluster.operational", "file:reservations:slots", "file:transactions", "host:power-schedules"];
        foreach (IDurableRepository store in new[] { local, remote })
        {
            NodeValue value = NodeValue.FromObject(Guid.NewGuid());
            DurableMutation[] edits = scopes.Select(scope => new DurableMutation(scope, Node, null, value)).ToArray();
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), edits).ConfigureAwait(true)).Outcome);
        }
        Assert.False(await local.ImportAsync(await remote.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        Guid pending = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await local.PrepareAsync(pending, [new("state:cluster", "pending", null, NodeValue.FromObject(1))]).ConfigureAwait(true)).Outcome);
        IReadOnlyList<DurableEntry> before = await local.GetConflictsAsync(string.Empty).ConfigureAwait(true);
        Assert.Equal(2 * scopes.Length, before.Count);
        string[] expected = before.Select(ContractJson.Hash).Order(StringComparer.Ordinal).ToArray();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using HistoryArchiveService history = new(local);
        await history.MaintainAsync(new(), new(), now).ConfigureAwait(true);
        Assert.Equal(expected, (await local.GetConflictsAsync(string.Empty).ConfigureAwait(true)).Select(ContractJson.Hash).Order(StringComparer.Ordinal));
        SqliteRepository third = new(Path.Combine(files.Root, "third.db"));
        Assert.Equal(EOutcome.Succeeded, (await third.ApplyBatchAsync(Guid.NewGuid(), [new("workflow:other", "another", null, NodeValue.FromObject(2))]).ConfigureAwait(true)).Outcome);
        Assert.False(await local.ImportAsync(WithBoundary(await third.ExportAsync().ConfigureAwait(true), now)).ConfigureAwait(true));
        Assert.True(await RequestedAsync(local).ConfigureAwait(true));
        await history.MaintainAsync(new(), new(), now).ConfigureAwait(true);
        Assert.False(await RequestedAsync(local).ConfigureAwait(true));
        Assert.Equal(expected, (await local.GetConflictsAsync(string.Empty).ConfigureAwait(true)).Select(ContractJson.Hash).Order(StringComparer.Ordinal));
        Assert.True(await local.HasPendingWriteAsync("state:cluster", "pending").ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await local.CommitAsync(pending).ConfigureAwait(true)).Outcome);
        Assert.False(await local.HasPendingWriteAsync("state:cluster", "pending").ConfigureAwait(true));
    }

    /// <summary>取得要求を下ろせない場合は基準点も公開せず、次の保守で同じ候補を保存します。</summary>
    /// <returns>実際の SQLite の書込み失敗と復旧後の保存結果です。</returns>
    [Fact]
    public async Task CheckpointAndRequestRollBackTogetherAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository local = new(path), remote = new(Path.Combine(files.Root, "remote.db"));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (SqliteRepository store in new[] { local, remote })
        {
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new("state:cluster", Node, null, NodeValue.FromObject(Guid.NewGuid()))]).ConfigureAwait(true)).Outcome);
        }
        Assert.False(await local.ImportAsync(WithBoundary(await remote.ExportAsync().ConfigureAwait(true), now)).ConfigureAwait(true));
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync().ConfigureAwait(true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_clear BEFORE UPDATE ON records
            WHEN NEW.kind='entry' AND json_extract(NEW.payload,'$.Key')='checkpoint-required'
            BEGIN SELECT RAISE(ABORT,'test checkpoint rejection'); END
            """;
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
        SqliteException error = Assert.Throws<SqliteException>(() => SqliteHistoryCheckpoints.Capture(path, new(), now));
        Assert.Contains("test checkpoint rejection", error.Message, StringComparison.Ordinal);
        Assert.Empty(SqliteHistoryCheckpoints.List(path));
        Assert.True(await RequestedAsync(local).ConfigureAwait(true));
        Assert.Equal(2, (await local.GetConflictsAsync("state:cluster").ConfigureAwait(true)).Count);
        command.CommandText = "DROP TRIGGER reject_clear";
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
        Assert.True(SqliteHistoryCheckpoints.Capture(path, new(), now));
        Assert.False(await RequestedAsync(local).ConfigureAwait(true));
        Assert.Equal(2, (await local.GetConflictsAsync("state:cluster").ConfigureAwait(true)).Count);
    }

    /// <summary>同じ取引で準備と競合を読み取っても、別の文書から予約を解放したり候補を消したりはできません。</summary>
    /// <returns>準備済みの内容を元の操作で確定でき、参照した候補は変わらないことを確認します。</returns>
    [Fact]
    public async Task PartialSavePreservesReservationsAndConflictsLoadedIntoAnotherDocumentAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.db");
        SqliteRepository local = new(path), remote = new(Path.Combine(files.Root, "remote.db"));
        foreach (SqliteRepository store in new[] { local, remote })
        {
            Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(Guid.NewGuid(), [new("state:cluster", Node, null, NodeValue.FromObject(Guid.NewGuid()))]).ConfigureAwait(true)).Outcome);
        }
        Assert.False(await local.ImportAsync(await remote.ExportAsync().ConfigureAwait(true)).ConfigureAwait(true));
        Guid pending = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await local.PrepareAsync(pending, [new("workflow:test", Node, null, NodeValue.FromObject(5))]).ConfigureAwait(true)).Outcome);
        using (SqliteSession session = new(path))
        {
            RepositoryDocument original = session.LoadAll();
            Assert.True(original.Prepared.ContainsKey(pending));
            Assert.Single(original.Conflicts);
            RepositoryDocument metadata = new();
            RepositoryCheckpointRequest.Set(metadata, false);
            session.Save(metadata);
            session.Commit();
        }
        Assert.True(await local.HasPendingWriteAsync("workflow:test", Node).ConfigureAwait(true));
        Assert.Equal(EOutcome.Succeeded, (await local.CommitAsync(pending).ConfigureAwait(true)).Outcome);
        Assert.Equal(5, (await local.ReadAsync("workflow:test", Node).ConfigureAwait(true))!.Value!.Json.GetInt32());
        Assert.Equal(2, (await local.GetConflictsAsync("state:cluster").ConfigureAwait(true)).Count);
    }

    /// <summary>単体の保存先と Core が使用する振り分け経由で、同じ DB を開きます。</summary>
    /// <returns>試験ごとに独立した保存先です。</returns>
    private static async Task<IDurableRepository> OpenAsync(string root, bool routed, CancellationToken cancellationToken = default)
        => routed ? await RepositoryFactory.CreateAsync(root, "test", new(), cancellationToken).ConfigureAwait(false)
                  : new SqliteRepository(Path.Combine(root, "state.db"));

    /// <summary>状態の変更を取り込んだときだけ基準点を要求する保持境界を付けます。</summary>
    /// <returns>他の履歴を失効させないスナップショットです。</returns>
    private static RepositorySnapshot WithBoundary(RepositorySnapshot snapshot, DateTimeOffset now)
        => snapshot with { HistoryBoundary = new HistoryRetentionBoundary(new Dictionary<ERetentionCategory, DateTimeOffset>(),
            new Dictionary<ERetentionCategory, DateTimeOffset>(), default, now, RetirementFormat: 1) };

    /// <summary>実際に保存された要求フラグを確認します。</summary>
    /// <returns>次回の保守で基準点を作成するかどうかです。</returns>
    private static async Task<bool> RequestedAsync(IDurableRepository store, CancellationToken cancellationToken = default)
        => (await store.ReadAsync(RepositoryHistoryGuard.Scope, RepositoryCheckpointRequest.Key, cancellationToken).ConfigureAwait(false))!.Value!.Json.GetBoolean();

    /// <summary>分断中の各保存先で独立に担当を確定します。</summary>
    /// <returns>保存処理の完了です。</returns>
    private static async Task SaveAssignmentAsync(IDurableRepository store, SourcePcAssignment assignment, CancellationToken cancellationToken = default)
    {
        DurableMutation[] mutations = [new(Assignment, Node, null, NodeValue.FromObject(assignment)), new("state:cluster", "equal", null, NodeValue.FromObject(1))];
        Assert.Equal(EOutcome.Succeeded, (await store.ApplyBatchAsync(assignment.OperationId, mutations, cancellationToken).ConfigureAwait(false)).Outcome);
    }

    /// <summary>同値の分岐だけが自動統合され、担当の現在版と並行版が揃っていることを確認します。</summary>
    /// <returns>保存されている候補の照合結果です。</returns>
    private static async Task AssertAssignmentsAsync(IDurableRepository store, string[] versions, CancellationToken cancellationToken = default)
    {
        (DurableEntry? current, IReadOnlyList<DurableEntry> conflicts) = await store.ReadWithConflictsAsync(Assignment, Node, cancellationToken).ConfigureAwait(false);
        Assert.Equal(versions[0], current!.Version);
        Assert.Equal(versions.Order(StringComparer.Ordinal), conflicts.Select(entry => entry.Version).Order(StringComparer.Ordinal));
        Assert.Empty(await store.GetConflictsAsync("state:cluster", cancellationToken).ConfigureAwait(false));
        Assert.Equal(versions.Order(StringComparer.Ordinal), (await store.ReadAsync("state:cluster", "equal", cancellationToken).ConfigureAwait(false))!.MergedVersions);
    }
}
