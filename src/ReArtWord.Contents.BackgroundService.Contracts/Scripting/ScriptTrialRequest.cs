using ReArtWord.Contents.BackgroundService.Contracts.Nodes;

namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>ユーザーが実行先を指定して開始する、保存や反映を伴わない一回の試験です。</summary>
/// <param name="OperationId">開始要求ごとに固定した識別子です。</param>
/// <param name="InstanceId">選択時の Peer の実体です。</param>
/// <param name="Project">テストするコードの版です。</param>
/// <param name="Inputs">仮の引数です。配置先の入力値は変更しません。</param>
/// <param name="Breakpoints">停止するファイル名と行の組です。未指定なら通常のテスト、空なら最初の実行行で止まります。</param>
/// <param name="ReceivedSessionId">同じ実体で前回の結果を受信できた場合、その試験の識別子です。</param>
public sealed record ScriptTrialRequest(Guid OperationId, Guid InstanceId, CustomNodeProject Project, IReadOnlyDictionary<string, NodeValue> Inputs, IReadOnlyList<string>? Breakpoints = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? ReceivedSessionId = null);
