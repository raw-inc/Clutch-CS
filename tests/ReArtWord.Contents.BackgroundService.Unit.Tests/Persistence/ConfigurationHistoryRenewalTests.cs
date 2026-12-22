using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Operational;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>設定の現在版は同じでも、版履歴の保持期間が異なる保存先への複製を検証します。</summary>
public sealed class ConfigurationHistoryRenewalTests
{
    /// <summary>片側だけに残った同一内容の履歴は、新しい保存の妨げにしません。</summary>
    /// <returns>旧履歴を再取込みしても新しい保存が競合せず、元の操作結果を維持することの確認です。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReinsertSameRevisionAsync(bool json, bool common)
    {
        using MediaTestFiles files = new();
        IDurableRepository origin = new SqliteRepository(Path.Combine(files.Root, "source.db"));
        IDurableRepository receiver = Store(files.Root, json);
        DurableMutation history = History(common, DateTimeOffset.UtcNow.AddDays(-31));
        Guid priorId = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await receiver.ApplyBatchAsync(priorId, [history])).Outcome);
        RepositorySnapshot old = await receiver.ExportAsync();
        DurableMutation current = new("workflows", "unrelated", null, NodeValue.FromObject(1));
        Guid operation = Guid.NewGuid();
        IReadOnlyList<DurableMutation> batch = await origin.StampAsync([current, History(common, DateTimeOffset.UtcNow)]);
        Assert.Equal(EOutcome.Succeeded, (await receiver.PrepareAsync(operation, batch)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await receiver.CommitAsync(operation)).Outcome);
        Assert.Equal(EOutcome.Succeeded, (await origin.ApplyBatchAsync(operation, batch)).Outcome);
        Assert.True(await receiver.ImportAsync(old));
        Assert.True(await origin.ImportAsync(await receiver.ExportAsync()));
        Assert.True(await origin.ImportAsync(old));
        Assert.Empty(await origin.GetConflictsAsync(history.Scope));
        Assert.Equal(operation.ToString("N"), (await origin.ReadAsync(history.Scope, history.Key))?.Version);
        Assert.Equal(priorId.ToString("N"), Assert.Single((await receiver.ReadReceiptAsync(priorId))!.Entries).Version);
    }

    /// <summary>反映条件、現在版の CAS、予約、未解消の分岐は通常の保護を維持します。</summary>
    /// <returns>一項目でも確認できないときはバッチのほかの変更も反映しないことの確認です。</returns>
    [Theory]
    [InlineData("policy")]
    [InlineData("payload")]
    [InlineData("current")]
    [InlineData("reservation")]
    [InlineData("conflict")]
    [InlineData("expected")]
    public async Task NonEquivalentWriteIsRejectedAsync(string mismatch)
    {
        using MediaTestFiles files = new();
        IDurableRepository origin = new SqliteRepository(Path.Combine(files.Root, "source.db"));
        IDurableRepository receiver = Store(files.Root, false);
        DurableMutation old = History(false, DateTimeOffset.UtcNow.AddDays(-31));
        DurableMutation next = History(false, DateTimeOffset.UtcNow);
        switch (mismatch)
        {
            case "policy":
                next = History(false, DateTimeOffset.UtcNow, EActivationPolicy.Explicit);
                break;
            case "payload":
                old = old with { Value = NodeValue.FromObject(new { Revision = old.Key }) };
                break;
            case "current":
                old = old with { Scope = "workflows" };
                next = next with { Scope = old.Scope };
                break;
            case "expected":
                next = next with { ExpectedVersion = "stale" };
                break;
        }
        Guid id = Guid.NewGuid();
        Assert.Equal(EOutcome.Succeeded, (await receiver.ApplyBatchAsync(id, [old])).Outcome);
        switch (mismatch)
        {
            case "reservation":
                Assert.Equal(EOutcome.Succeeded, (await receiver.PrepareAsync(Guid.NewGuid(), [old with { ExpectedVersion = id.ToString("N") }])).Outcome);
                break;
            case "conflict":
                SqliteRepository fork = new(Path.Combine(files.Root, "fork.db"));
                Assert.Equal(EOutcome.Succeeded, (await fork.ApplyBatchAsync(Guid.NewGuid(), [History(false, DateTimeOffset.UtcNow.AddDays(-1))])).Outcome);
                Assert.False(await receiver.ImportAsync(await fork.ExportAsync()));
                break;
        }
        DurableMutation change = new("workflows", "other", null, NodeValue.FromObject(1));
        IReadOnlyList<DurableMutation> batch = await origin.StampAsync([change, next]);
        Assert.Equal(EOutcome.Failed, (await receiver.PrepareAsync(Guid.NewGuid(), batch)).Outcome);
        Assert.Null(await receiver.ReadAsync(change.Scope, change.Key));
        Assert.Equal(id.ToString("N"), (await receiver.ReadAsync(old.Scope, old.Key))?.Version);
    }

    /// <summary>保存時刻を除く設定と反映方針を、製品と同じ形式で保存します。</summary>
    /// <returns>内容で識別する履歴の追加です。</returns>
    private static DurableMutation History(bool common, DateTimeOffset at, EActivationPolicy policy = EActivationPolicy.Auto)
    {
        if (common)
        {
            ClusterOperationalSettings settings = new("UTC", default, default, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
            ClusterOperationalSnapshot snapshot = new(settings, ContractJson.Hash(settings), at);
            return new("cluster.operational.history", snapshot.Revision, null, NodeValue.FromObject(new ClusterConfigurationStored(snapshot, policy)));
        }
        WorkflowDefinition definition = new("lights", "Lights", [], [], Enabled: true);
        StoredWorkflow stored = new(definition, ContractJson.Hash(definition), at, policy);
        return new("workflow.history:" + definition.Id, stored.Revision, null, NodeValue.FromObject(stored));
    }

    /// <summary>送信側と別の保存先を作成します。</summary>
    /// <returns>受信側のリポジトリです。</returns>
    private static IDurableRepository Store(string root, bool json)
    {
        if (json)
        {
            return new JsonFileRepository(Path.Combine(root, "receiver.json"));
        }
        return new SqliteRepository(Path.Combine(root, "receiver.db"));
    }
}
