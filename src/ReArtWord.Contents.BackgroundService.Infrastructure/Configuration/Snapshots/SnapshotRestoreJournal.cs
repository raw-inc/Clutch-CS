using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;

/// <summary>保存結果の履歴を整理しても、復元が終わるまでは操作記録から続きの段階を確認できます。</summary>
internal sealed class SnapshotRestoreJournal(IDurableRepository repository)
{
    private static string Scope => "cluster:configuration-operations:restore";
    private DurableEntry? entry;
    private ConfigurationOperation? operation;

    /// <summary>開始時の条件とともに、元操作の確認済みの段階を読み取ります。</summary>
    /// <returns>編集保護、退避、解放待ちの記録です。</returns>
    internal async Task<SnapshotRestoreProgress> LoadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        entry = await repository.ReadAsync(Scope, id.ToString("N"), cancellationToken).ConfigureAwait(false);
        operation = entry?.Value?.Json.Deserialize<ConfigurationOperation>() ?? throw new InvalidDataException("復元操作を確認できません。");
        return operation.RestoreProgress ?? new(null, [], null, []);
    }

    /// <summary>同じ復元を別の照会が進めた場合、古い判断で確定結果を上書きしません。</summary>
    /// <returns>新しい段階の保存完了です。</returns>
    internal async Task SaveAsync(SnapshotRestoreProgress progress, CancellationToken cancellationToken = default)
    {
        if (entry is null || operation is null)
        {
            throw new InvalidOperationException("復元の開始記録がありません。");
        }
        ConfigurationOperation updated = operation with { RestoreProgress = progress };
        DurableReceipt receipt = await repository.ApplyBatchAsync(OperationIdentity.Create(shared: false),
            [new(Scope, entry.Key, entry.Version, NodeValue.FromObject(updated))], cancellationToken).ConfigureAwait(false);
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            throw new IOException("復元の進捗を保存できませんでした。");
        }
        entry = receipt.Entries.Single();
        operation = updated;
    }
}
