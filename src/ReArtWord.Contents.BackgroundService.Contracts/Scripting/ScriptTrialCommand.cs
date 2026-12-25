namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>特定の試験に対するデバッグ操作です。</summary>
/// <param name="SessionId">開始時の識別子です。</param>
/// <param name="Sequence">表示中の停止回を識別します。</param>
/// <param name="Action">続行、ステップ、または試験の停止です。</param>
public sealed record ScriptTrialCommand(Guid SessionId, int Sequence, string Action);
