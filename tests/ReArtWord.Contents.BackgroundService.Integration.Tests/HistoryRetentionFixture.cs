using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Contracts.Retention;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>実 Core の試験用保存先で、複製結果の保護と履歴整理を別々に確認します。</summary>
internal static class HistoryRetentionFixture
{
    /// <summary>稼働中の試験用 Core と同じ保存先を開きます。</summary>
    /// <returns>試験用 Peer の保存先です。</returns>
    internal static Task<IDurableRepository> OpenAsync(CorePeer peer, string peerId)
        => RepositoryFactory.CreateAsync(Path.Combine(peer.DirectoryPath, "state"), peerId, new(EStorageBackend.Sqlite));

    /// <summary>タイマーの処理終了とは別に、予定位置を進めた取引の確定通知を確認します。</summary>
    /// <returns>予定位置に対応する操作だけを確認し、ほかの処理の完了は待ちません。</returns>
    internal static async Task WaitForCursorSettlementAsync(IDurableRepository origin, IDurableRepository receiver, string workflowId)
    {
        DurableEntry cursor = Assert.Single(await origin.ListAsync(ScheduleCursorStore.ScopePrefix + workflowId).ConfigureAwait(true));
        await WaitForSettlementAsync(origin, receiver, Guid.Parse(cursor.Version)).ConfigureAwait(true);
    }

    /// <summary>確定通知より先に相手を停止すると、再参加後の照合に必要な保存結果は期限を過ぎても削除されません。</summary>
    /// <returns>両側の保存と保護解除を確認してから、履歴の保持期限を検証できるようにします。</returns>
    internal static Task WaitForSettlementAsync(IDurableRepository origin, IDurableRepository receiver, Guid operation)
    {
        string key = operation.ToString("N");
        return CorePeer.WaitAsync(async token =>
            (await origin.ReadReceiptAsync(operation, token).ConfigureAwait(false))?.Outcome == EOutcome.Succeeded
            && (await receiver.ReadReceiptAsync(operation, token).ConfigureAwait(false))?.Outcome == EOutcome.Succeeded
            && await origin.ReadAsync("cluster:replication-settlements", key, token).ConfigureAwait(false) is null
            && await origin.ReadAsync("cluster:replication-holds", key, token).ConfigureAwait(false) is null
            && await receiver.ReadAsync("cluster:replication-holds", key, token).ConfigureAwait(false) is null);
    }

    /// <summary>未確定の複製そのものを検証する場合もあるため、ここでは確定通知を待ちません。</summary>
    /// <returns>履歴保守後の保存先です。</returns>
    internal static async Task<IDurableRepository> MaintainAsync(CorePeer peer, string peerId)
    {
        IDurableRepository store = await OpenAsync(peer, peerId).ConfigureAwait(true);
        await MaintainAsync(store).ConfigureAwait(true);
        return store;
    }

    /// <summary>システムの時計は変更せず、履歴保守の基準日だけを進めます。</summary>
    /// <returns>索引作成・圧縮・期限削除の完了です。</returns>
    internal static async Task MaintainAsync(IDurableRepository store)
    {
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
    }
}
