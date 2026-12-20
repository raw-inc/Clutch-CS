using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Snapshots;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Snapshots;

/// <summary>保護と退避の確定、解放直前の結果を元の復元操作に結び付けます。</summary>
/// <param name="Protection">編集保護の範囲を確認したときの指紋です。</param>
/// <param name="Backups">退避の保存操作 ID と、保存を確認した内容の指紋です。</param>
/// <param name="BeforeRelease">すべての対象の実行・補償が終わった時点の結果です。</param>
/// <param name="Locked">解除を確認する必要がある対象です。</param>
internal sealed record SnapshotRestoreProgress(string? Protection, Dictionary<Guid, string> Backups, SnapshotRestoreResult? BeforeRelease, SnapshotTarget[] Locked);
