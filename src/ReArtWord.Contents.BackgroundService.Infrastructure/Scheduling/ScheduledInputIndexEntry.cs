namespace ReArtWord.Contents.BackgroundService.Infrastructure.Scheduling;

/// <summary>引継ぎ要否を判断するための、本文を含まない予定入力の情報です。</summary>
/// <param name="Id">元の一件の実行ID。</param>
/// <param name="WorkflowId">元のワークフロー。</param>
/// <param name="Bytes">保持する入力のJSONサイズ。</param>
/// <param name="OwnerPeerId">現在の管理Peer。</param>
/// <param name="OwnerInstanceId">管理Peerの起動ID。</param>
/// <param name="DispatchPermitted">配送の開始許可を確定したか。</param>
internal sealed record ScheduledInputIndexEntry(Guid Id, string WorkflowId, long Bytes, string OwnerPeerId, Guid OwnerInstanceId, bool DispatchPermitted)
{
    /// <summary>索引と本文のどちらか一方だけを根拠に、配送許可を取り消したり管理先を替えたりしません。</summary>
    /// <returns>同じ未完了入力の管理先と配送許可が一致しているかどうかです。</returns>
    internal bool Matches(ScheduledInputRecord record)
        => Id == record.Id && string.Equals(WorkflowId, record.WorkflowId, StringComparison.Ordinal)
            && string.Equals(OwnerPeerId, record.OwnerPeerId, StringComparison.Ordinal) && OwnerInstanceId == record.OwnerInstanceId
            && DispatchPermitted == record.DispatchPermitted && record.Outcome is null;
}
