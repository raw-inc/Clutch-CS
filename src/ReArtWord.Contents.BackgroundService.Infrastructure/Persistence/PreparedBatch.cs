namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;

/// <summary>確定前に永続予約した変更内容です。</summary>
/// <param name="Fingerprint">内容の検査値。</param>
/// <param name="Mutations">予約変更。</param>
/// <param name="OperationId">予約操作。</param>
internal sealed record PreparedBatch(string Fingerprint, IReadOnlyList<DurableMutation> Mutations, Guid OperationId)
{
    /// <summary>複製元が全員の結果を照合する前に、参加者が準備や確定結果を失わないようにします。</summary>
    internal static void Register(Documents.RepositoryDocument document, PreparedBatch prepared)
    {
        document.Prepared.Add(prepared.OperationId, prepared);
        if (prepared.Mutations[0].AwaitAcknowledgement)
        {
            Replication.ReplicationHold.Reserve(document, prepared.OperationId, prepared.Fingerprint);
        }
    }
}
