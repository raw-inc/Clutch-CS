using ReArtWord.Contents.BackgroundService.Contracts.Nodes;

namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>実行中は停止位置、完了後はこの一回の結果だけを返します。</summary>
/// <param name="SessionId">開始要求の識別子です。</param>
/// <param name="Pause">実際に子プロセスが停止した位置です。</param>
/// <param name="Result">実行結果です。未完了のときには省略します。</param>
/// <param name="ExceptionType">入口の関数が投げた例外の型です。実行環境の準備や通信の失敗では省略します。</param>
public sealed record ScriptTrialState(Guid SessionId, ScriptPause? Pause, NodeResult? Result,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExceptionType = null);
