using System.Text.Json;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Replication;

/// <summary>元の複製が確定した後、各参加者が保持している照合用の記録を保守対象へ戻す通知です。</summary>
/// <param name="Id">複製の操作 ID です。</param>
/// <param name="Fingerprint">準備時に固定した変更内容の指紋です。</param>
internal sealed record ReplicationRelease(Guid Id, string Fingerprint)
{
    /// <summary>この保存先の確認待ちを表すキーです。</summary>
    /// <returns>参加先の保護または複製元の通知待ちの保存キーです。</returns>
    internal string Address(bool settlement)
    {
        string scope = settlement ? ReplicationSettlement.Scope
                                  : ReplicationHold.Scope;
        return DurableRepository.GetAddress(scope, Id.ToString("N"));
    }

    /// <summary>別の内容で同じ ID を指定した通知を拒否します。</summary>
    /// <returns>準備時の要求に対する通知かどうかです。</returns>
    internal bool Matches(DurableEntry hold, bool settlement)
    {
        string key = Id.ToString("N");
        if (Id == Guid.Empty || string.IsNullOrEmpty(Fingerprint) || !string.Equals(key, hold.Key, StringComparison.Ordinal))
        {
            return false;
        }
        if (settlement)
        {
            return this == hold.Value?.Json.Deserialize<ReplicationSettlement>()?.Release;
        }
        return string.Equals(Fingerprint, hold.Value?.GetString(), StringComparison.Ordinal);
    }
}
