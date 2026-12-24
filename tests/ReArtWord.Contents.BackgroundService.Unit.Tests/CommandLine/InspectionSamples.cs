using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Updates;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Releases;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Scheduling;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>CLI が実際に受け取る契約型で、影響確認と更新予約の応答を組み立てます。</summary>
internal static class InspectionSamples
{
    /// <summary>予約した更新の ID です。</summary>
    internal static readonly Guid UpdateId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    /// <summary>予約の作成・変更を受け付けた操作の ID です。</summary>
    internal static readonly Guid ChangeId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    /// <summary>外部への影響は不明でも、設定の差分は取得できた例です。</summary>
    /// <returns>反映時の照合に使うトークンを含む応答です。</returns>
    internal static ConfigurationImpactPreview Impact(string target)
        => new(target, "candidate", "current", "confirmation-token", [new("/enabled", "false", "true", false)],
            ["New inputs"], ["External effects"], false);

    /// <summary>待機中の未実行と、開始せずに終了した予約を区別します。</summary>
    /// <returns>更新本体の結果を取得できた場合だけ、その内容を含む予約です。</returns>
    internal static UpdateScheduleView View(EUpdateScheduleState state = EUpdateScheduleState.Completed, EOutcome outcome = EOutcome.Succeeded)
    {
        ReleaseManifest release = new("example", "win-x64", "core.exe", [new("core.exe", 100, new string('a', 64))], []);
        ClusterUpdateRequest request = new(UpdateId, release, "fixture", ["render"], EUpdateFailurePolicy.KeepCompatibleMixed);
        UpdateSchedulePlan plan = new(DateTimeOffset.UnixEpoch, 60, request);
        Dictionary<string, Guid> instances = new(StringComparer.Ordinal) { ["render"] = Guid.Parse("33333333-3333-4333-8333-333333333333") };
        ClusterUpdateStatus? update = null;
        if (state is EUpdateScheduleState.Completed or EUpdateScheduleState.Running)
        {
            update = new(request, outcome, state == EUpdateScheduleState.Completed, []);
        }
        return new("version", new("render", plan, instances, state, outcome, update));
    }
}
