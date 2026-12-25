namespace ReArtWord.Contents.BackgroundService.Contracts.Terminal;

/// <summary>計画の確認時に固定した実体と通信経路です。</summary>
/// <param name="ClusterId">クラスター。</param>
/// <param name="PeerId">ピア。</param>
/// <param name="HostId">ホスト。</param>
/// <param name="InstanceId">ピアの実体。</param>
/// <param name="Route">通信に使う経路。</param>
/// <param name="ObservedAt">最後に検出した時刻。</param>
/// <param name="Status">ピアの状態。</param>
/// <param name="Reason">使用できない理由。</param>
/// <param name="Principal">確認済みの実行ユーザー。</param>
public sealed record TerminalTarget(string ClusterId, string PeerId, string HostId, Guid InstanceId, string? Route, DateTimeOffset ObservedAt, string Status,
    string? Reason, TerminalPrincipal? Principal);
