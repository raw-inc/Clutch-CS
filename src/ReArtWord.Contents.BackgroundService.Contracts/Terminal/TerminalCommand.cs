namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>ローカルの管理端末が ClientHost に渡す要求です。</summary>
/// <param name="Action">実行する操作。</param>
/// <param name="Cluster">対象のクラスター。</param>
/// <param name="Peers">明示したピア名。</param>
/// <param name="All">検出した全件を選ぶか。</param>
/// <param name="Exclude">全件から除くピア名。</param>
/// <param name="Privilege">明示した実行権限。</param>
/// <param name="Application">直接起動するアプリ。</param>
/// <param name="Shell">一覧から選んだシェル。</param>
/// <param name="SessionId">共有端末。</param>
/// <param name="PlanId">確認済みの計画。</param>
/// <param name="OperationId">開始または照会の操作。</param>
/// <param name="ExpectCount">除外後のピア数。</param>
/// <param name="Parallel">同時実行数。</param>
/// <param name="AllowSameHost">同じホストへの複数回の起動を認めるか。</param>
/// <param name="Detached">受付後すぐに戻るか。</param>
/// <param name="Confirmation">表示した接続先と所有者を再照合する値。</param>
public sealed record TerminalCommand(string Action, string Cluster, IReadOnlyList<string> Peers, bool All, IReadOnlyList<string> Exclude, string Privilege,
    TerminalApplication? Application = null, string? Shell = null, Guid? SessionId = null, Guid? PlanId = null,
    Guid? OperationId = null, int? ExpectCount = null, int Parallel = 1, bool AllowSameHost = false, bool Detached = false,
    string? Confirmation = null);
