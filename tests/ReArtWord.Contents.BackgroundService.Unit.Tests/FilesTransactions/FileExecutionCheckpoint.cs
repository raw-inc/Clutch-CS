using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files.Transactions;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.FilesTransactions;

/// <summary>書き込み開始前の終了と、実行開始後の応答待ちを区別します。</summary>
internal static class FileExecutionCheckpoint
{
    /// <summary>開始通知が届かないまま終了した操作は、終了時の段階と理由をその場で報告します。</summary>
    /// <returns>開始後の取消や結果照会は呼び出し元で個別に検証します。</returns>
    internal static Task WaitAsync(Task signal, Task<FileTransactionResult> operation, CancellationToken cancellationToken = default)
        => TestCheckpoint.WaitAsync(signal, operation, result => "書き込み開始前に終了しました。" + Describe(result), cancellationToken);

    /// <summary>全体だけでなく、対象ごとの補償と解放が完了したことを確認します。</summary>
    internal static void AssertRecovered(FileTransactionResult result, EOutcome expected)
    {
        EOutcome compensation = expected == EOutcome.Failed ? EOutcome.Succeeded
                                                            : EOutcome.NotExecuted;
        Assert.True(result.Outcome == expected && result.ReservationRelease?.Outcome == EOutcome.Succeeded
            && result.Targets.Count != 0 && result.Targets.All(target => target.Compensation.Outcome == compensation && target.Release.Outcome == EOutcome.Succeeded),
            $"期待した最終結果: {expected}、補償: {compensation}、退避・予約の解放: {EOutcome.Succeeded}。{Describe(result)}");
    }

    /// <summary>ファイルの内容を出力せずに、どの実体の処理が未確定かを示します。</summary>
    /// <returns>元の操作と各対象の理由コードです。</returns>
    internal static string Describe(FileTransactionResult result)
    {
        IEnumerable<string> targets = result.Targets.Select(target =>
            $"{target.PeerId}/{target.InstanceId} 退避: {Phase(target.Preparation)}、実行: {target.Execution.Outcome}/{target.Execution.ReasonCode}、補償: {Phase(target.Compensation)}、退避解放: {Phase(target.Release)}");
        return $"操作 {result.OperationId}: {result.Outcome}/{result.Reason}、予約解放: {Phase(result.ReservationRelease)}。"
            + Environment.NewLine + string.Join(Environment.NewLine, targets);
    }

    /// <summary>未着手の段階を確認不能や失敗と区別します。</summary>
    /// <returns>段階の結果と理由です。</returns>
    private static string Phase(FilePhaseResult? phase) => phase is null ? "未着手"
                                                                         : $"{phase.Outcome}/{phase.Reason}";
}
