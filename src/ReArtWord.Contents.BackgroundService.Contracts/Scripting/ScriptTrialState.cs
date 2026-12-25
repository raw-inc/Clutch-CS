using ReArtWord.Contents.BackgroundService.Contracts.Nodes;

namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>実行中は停止位置、完了後はこの一回の結果だけを返します。</summary>
/// <param name="SessionId">開始要求の識別子です。</param>
/// <param name="Pause">実際に子プロセスが停止した位置です。</param>
/// <param name="Result">実行結果です。未完了のときには省略します。</param>
public sealed record ScriptTrialState(Guid SessionId, ScriptPause? Pause, NodeResult? Result);
