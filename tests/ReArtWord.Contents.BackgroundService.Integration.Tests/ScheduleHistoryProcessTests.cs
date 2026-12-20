using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;
using Xunit;
using Xunit.Abstractions;
using static ReArtWord.Contents.BackgroundService.Integration.Tests.ScheduleHandoffTests;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>履歴の期限を越えた実 Core で、既存の受付位置と新しい日時指定を確認します。</summary>
public sealed class ScheduleHistoryProcessTests(ITestOutputHelper output)
{
    /// <summary>未完了入力がなくても残る索引と、発火前・発火済みの二つの位置を同じ DB で再開します。</summary>
    /// <returns>既存の回を繰り返さず、新規ワークフローだけが一度動くことの確認です。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpirationAndRestartDoNotBlockAnUnrelatedTimerAsync(bool rejoin)
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer peer = new(cluster, "a", port, true, "host-a", 900);
        CorePeer second = new(cluster, "b", port, false, "host-b", 100);
        await using ConfiguredAsyncDisposable lifetime = peer.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        output.WriteLine(peer.DirectoryPath);
        string root = Path.Combine(peer.DirectoryPath, "content");
        Directory.CreateDirectory(root);
        string once = Path.Combine(root, "once.txt");
        string future = Path.Combine(root, "future.txt");
        string added = Path.Combine(root, "added.txt");
        foreach (string path in new[] { once, future, added })
        {
            await File.WriteAllTextAsync(path, string.Empty).ConfigureAwait(true);
        }
        await peer.StartAsync().ConfigureAwait(true);
        await ReadyAsync(peer).ConfigureAwait(true);
        if (rejoin)
        {
            await JoinAsync(peer, second).ConfigureAwait(true);
        }
        await SaveAsync(peer, "future", future, DateTimeOffset.UtcNow.AddYears(1)).ConfigureAwait(true);
        await SaveAsync(peer, "once", once, DateTimeOffset.UtcNow.AddSeconds(1)).ConfigureAwait(true);
        await WaitForCompletionAsync(peer, "once", once).ConfigureAwait(true);
        if (rejoin)
        {
            await second.StopAsync().ConfigureAwait(true);
            await MaintainAsync(second, "b").ConfigureAwait(true);
        }
        IDurableRepository store = await MaintainAsync(peer, "a").ConfigureAwait(true);
        DurableEntry cursor = Assert.Single(await store.ListAsync(ScheduleCursorStore.ScopePrefix + "once").ConfigureAwait(true));
        Assert.Equal("Persistence.HistoryExpired", (await store.ReadReceiptAsync(Guid.Parse(cursor.Version)).ConfigureAwait(true))?.Reason);
        await peer.StopAsync().ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        await ReadyAsync(peer).ConfigureAwait(true);
        if (rejoin)
        {
            await JoinAsync(peer, second).ConfigureAwait(true);
        }
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement status = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
            JsonElement[] sources = status.GetProperty("sources").EnumerateArray().ToArray();
            return sources.Any(item => item.GetProperty("workflowId").GetString() is "future" && item.GetProperty("status").GetProperty("state").GetString() is "listening")
                && sources.Any(item => item.GetProperty("workflowId").GetString() is "once" && item.GetProperty("result").ValueKind == JsonValueKind.Object
                    && item.GetProperty("result").GetProperty("route").GetString() is "alreadyCompleted");
        }).ConfigureAwait(true);
        await SaveAsync(peer, "new", added, DateTimeOffset.UtcNow.AddSeconds(1)).ConfigureAwait(true);
        await WaitForCompletionAsync(peer, "new", added).ConfigureAwait(true);
        Assert.Equal("tick\n", await File.ReadAllTextAsync(once).ConfigureAwait(true));
        Assert.Equal("tick\n", await File.ReadAllTextAsync(added).ConfigureAwait(true));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(future).ConfigureAwait(true));
        Assert.Null((await peer.GetAsync<JsonElement>("status").ConfigureAwait(true)).GetProperty("scheduleProblem").GetString());
        if (rejoin)
        {
            Assert.Null((await second.GetAsync<JsonElement>("status").ConfigureAwait(true)).GetProperty("scheduleProblem").GetString());
        }
    }

    /// <summary>保存時にいなかった Core が、元の担当の復帰を待たずに完了済みの回を識別します。</summary>
    /// <returns>元の担当停止後の完了理由と、出力が一度だけであることを確認します。</returns>
    [Fact]
    public async Task LateJoinerRecognizesCompletedTimerAfterOwnerStopsAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer first = new(cluster, "a", port, true, "host-a", 900);
        CorePeer second = new(cluster, "b", port, false, "host-b", 100);
        await using ConfiguredAsyncDisposable firstLifetime = first.ConfigureAwait(true);
        await using ConfiguredAsyncDisposable secondLifetime = second.ConfigureAwait(true);
        await first.StartAsync().ConfigureAwait(true);
        await ReadyAsync(first).ConfigureAwait(true);
        string path = Path.Combine(first.DirectoryPath, "once.txt");
        await File.WriteAllTextAsync(path, string.Empty).ConfigureAwait(true);
        NodeDefinition timer = new("timer", "scheduling.timer", JsonSerializer.SerializeToElement(new { mode = "once", at = DateTimeOffset.UtcNow, missed = "delay" }), StartOnLoad: true);
        WorkflowDefinition definition = new("once", "Once", [timer, Append("append", path) with { Target = null }],
            [new("timer", "value", "append", "trigger")], Enabled: true);
        WorkflowSaveResult saved = await first.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        await WaitForCompletionAsync(first, definition.Id, path).ConfigureAwait(true);
        IDurableRepository store = await MaintainAsync(first, "a").ConfigureAwait(true);
        DurableEntry cursor = Assert.Single(await store.ListAsync(ScheduleCursorStore.ScopePrefix + definition.Id).ConfigureAwait(true));
        Assert.Equal("Persistence.HistoryExpired", (await store.ReadReceiptAsync(Guid.Parse(cursor.Version)).ConfigureAwait(true))?.Reason);

        await JoinAsync(first, second).ConfigureAwait(true);
        await first.StopAsync().ConfigureAwait(true);
        await CorePeer.WaitAsync(async token =>
        {
            JsonElement status = await second.GetAsync<JsonElement>("status", token).ConfigureAwait(true);
            return status.GetProperty("coordinator").GetString() is "b"
                && status.GetProperty("sources").EnumerateArray().Any(item => item.GetProperty("workflowId").GetString() is "once"
                    && item.GetProperty("result").ValueKind == JsonValueKind.Object && item.GetProperty("result").GetProperty("route").GetString() is "alreadyCompleted");
        }).ConfigureAwait(true);
        Assert.Equal("tick\n", await File.ReadAllTextAsync(path).ConfigureAwait(true));
    }

    /// <summary>別の Peer にもタイマーの保存と確認が及ぶよう、両方の参加を待ちます。</summary>
    /// <returns>保存先となる二台の参加確認です。</returns>
    private static async Task JoinAsync(CorePeer first, CorePeer second)
    {
        await second.StartAsync().ConfigureAwait(true);
        await ReadyAsync(second).ConfigureAwait(true);
        await CorePeer.WaitAsync(async token => (await first.GetAsync<JsonElement>("status", token).ConfigureAwait(true)).GetProperty("peers").EnumerateArray()
            .Count(peer => peer.GetProperty("status").GetString() is "ready") == 2).ConfigureAwait(true);
    }

    /// <summary>時計を変更せず、履歴保守の基準日だけを圧縮・削除の期限後へ進めます。</summary>
    /// <returns>試験用の保守後の保存先です。</returns>
    internal static async Task<IDurableRepository> MaintainAsync(CorePeer peer, string peerId)
    {
        IDurableRepository store = await RepositoryFactory.CreateAsync(Path.Combine(peer.DirectoryPath, "state"), peerId, new(EStorageBackend.Sqlite)).ConfigureAwait(true);
        using HistoryArchiveService archive = new(store);
        DataRetentionSettings policy = new(7, 30);
        DateTimeOffset start = DateTimeOffset.UtcNow;
        foreach (int days in new[] { 0, 9, 32 })
        {
            for (int pass = 0; pass < 10; pass++)
            {
                await archive.MaintainAsync(new(), policy, start.AddDays(days)).ConfigureAwait(true);
            }
        }
        return store;
    }

    /// <summary>PC 選択を介さず、タイマーが発火した回数をファイルの行数で確認できるようにします。</summary>
    /// <returns>実際の有効化結果です。</returns>
    private static async Task SaveAsync(CorePeer peer, string id, string path, DateTimeOffset due)
    {
        NodeDefinition timer = new("timer", "scheduling.timer", JsonSerializer.SerializeToElement(new { mode = "once", at = due, timeZoneId = "UTC" }),
            Target: new(EExecutionScope.One, ["a"]), StartOnLoad: true);
        WorkflowDefinition definition = new(id, id, [timer, Append("append", path)], [new("timer", "value", "append", "trigger")], Enabled: true);
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
    }

    /// <summary>追記の実施だけでなく、終了記録が確定して管理対象から外れるまで確認します。</summary>
    /// <returns>発火と結果保存の完了です。</returns>
    private static Task WaitForCompletionAsync(CorePeer peer, string workflow, string path) => CorePeer.WaitAsync(async token =>
    {
        JsonElement status = await peer.GetAsync<JsonElement>("status", token).ConfigureAwait(false);
        return status.GetProperty("sources").EnumerateArray().Any(item => string.Equals(item.GetProperty("workflowId").GetString(), workflow, StringComparison.Ordinal)
                && item.GetProperty("status").GetProperty("state").GetString() is "completed")
            && status.GetProperty("schedules").GetProperty("locallyManagedInputs").GetInt32() == 0
            && File.Exists(path) && string.Equals(await FileObservation.ReadFirstAppendAsync(path, token).ConfigureAwait(false), "tick\n", StringComparison.Ordinal);
    });
}
