using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;

/// <summary>固定要求と各段階を別Peerの回復にも残します。</summary>
internal sealed record FileTransactionOperation(string Fingerprint, FileTransactionRequest Request, IReadOnlyList<PeerInfo> Members, string OwnerPeerId, Guid OwnerInstanceId, FileLease? Lease, FileTransactionResult Result, bool ReservationConfirmed = false)
{
    /// <summary>要求の保存が確定するまでは段階ごとの受付期限と保存試行を保持します。</summary>
    [JsonIgnore]
    internal Dictionary<Guid, FileStageSave> PendingSaves
    {
        get; init;
    } = [];

    /// <summary>要求の保存形式から復元し、回復時に生成方式を変更しません。</summary>
    [JsonIgnore]
    internal EDerivedIdFormat IdentityFormat
    {
        get; init;
    }
}
