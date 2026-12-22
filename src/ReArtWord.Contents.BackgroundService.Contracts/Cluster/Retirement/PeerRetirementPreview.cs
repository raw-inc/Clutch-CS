namespace ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;

/// <summary>同じクラスタの参加者が確認した退役の影響範囲です。</summary>
/// <param name="Target">退役対象です。</param>
/// <param name="Coordinator">確定を担当する Peer です。</param>
/// <param name="LastSeen">担当が最後に通信を確認した日時です。</param>
/// <param name="Members">現在接続している確認先です。</param>
/// <param name="Impacts">設定や元の操作に残る参照です。</param>
/// <param name="Confirmation">対象、参加実体、影響範囲を固定する確認値です。</param>
/// <param name="Reason">確定できない理由です。</param>
public sealed record PeerRetirementPreview(
    PeerRetirementTarget Target,
    string? Coordinator,
    DateTimeOffset? LastSeen,
    IReadOnlyList<string> Members,
    IReadOnlyList<PeerRetirementImpact> Impacts,
    string? Confirmation,
    string? Reason);
