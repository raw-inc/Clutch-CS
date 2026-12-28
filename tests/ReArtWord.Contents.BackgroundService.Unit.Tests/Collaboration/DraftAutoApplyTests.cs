using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Collaboration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Infrastructure.Collaboration;
using ReArtWord.Contents.BackgroundService.Contracts.Scripting;
using ReArtWord.Contents.BackgroundService.Nodes.Scripting;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Collaboration;

/// <summary>共有草稿の自動反映が既定で停止し、明示設定後も通常保存の境界を守ることを確認します。</summary>
public sealed class DraftAutoApplyTests
{
    /// <summary>共同編集の安定待機を過ぎても、検証直後のコードを稼働中の配置へ配りません。</summary>
    /// <returns>共有草稿と保存版が独立していることの確認です。</returns>
    [Fact]
    public async Task AnalyzedCustomNodeStillNeedsExplicitPublicationAsync()
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        ScriptAnalysisRequest code = Scripting.CustomNodeTests.Request("csharp");
        CustomNodeProject project = new(code, "Lighting", [], await ScriptAnalysisService.AnalyzeAsync(code));
        WorkflowDefinition original = project.Document("dimmer", "Dimmer");
        WorkflowSaveResult saved = await fixture.Store.SaveAsync(new(Guid.NewGuid(), original, null));
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        DraftView view = (await fixture.Collaboration.GetDraftAsync(original.Id))!;
        DraftView shared = await fixture.Collaboration.ApplyChangesAsync(DraftAutoApplyFixture.Change(view, original with { Name = "Edited" }));
        Assert.Empty(shared.Validation);
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        await fixture.Apply.TickAsync();
        Assert.Equal(saved.Revision, (await fixture.Store.GetAsync(original.Id))!.Revision);
        Assert.Equal("Edited", (await fixture.Collaboration.GetDraftAsync(original.Id))!.Definition.Name);
    }

    /// <summary>日時だけが前後しても2秒の安定待機を省略・延長せず、同じ変更を一度だけ反映します。</summary>
    /// <returns>実保存と実UDPを通した安定待機です。</returns>
    [Theory]
    [InlineData(-3600)]
    [InlineData(3600)]
    public async Task ClockCorrectionsPreserveDraftSettlingAndSingleApplicationAsync(int correction)
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        await fixture.EditAsync("clock-corrected");
        await fixture.Apply.TickAsync();
        fixture.Clock.Adjust(TimeSpan.FromSeconds(correction));
        await fixture.Apply.TickAsync();
        Assert.Equal(1, fixture.Activations);
        fixture.Clock.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1));
        await fixture.Apply.TickAsync();
        Assert.Equal(1, fixture.Activations);
        fixture.Clock.Advance(TimeSpan.FromTicks(1));
        await fixture.Apply.TickAsync();
        Assert.Equal(2, fixture.Activations);
        Assert.Equal("clock-corrected", (await fixture.Store.GetAsync("flow"))!.Definition.Name);
        fixture.Clock.Adjust(TimeSpan.FromSeconds(-correction * 2));
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        await fixture.Apply.TickAsync();
        Assert.Equal(2, fixture.Activations);
    }

    /// <summary>通常の草稿共有間隔で編集が続く間は、履歴とスナップショットを増やしません。</summary>
    /// <returns>連続した変更が一回の保存へまとまることです。</returns>
    [Fact]
    public async Task ContinuousSharedEditsAreBatchedWithoutIntermediateSnapshots()
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        int snapshots = (await fixture.Repository.ListAsync("snapshots")).Count;
        for (int edit = 0; edit < 20; edit++)
        {
            await fixture.EditAsync("editing " + edit);
            await fixture.Apply.TickAsync();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1500));
            await fixture.Apply.TickAsync();
        }
        Assert.Equal(1, fixture.Activations);
        Assert.Equal(snapshots, (await fixture.Repository.ListAsync("snapshots")).Count);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Apply.TickAsync();
        Assert.Equal(2, fixture.Activations);
        Assert.Equal("editing 19", (await fixture.Store.GetAsync("flow"))!.Definition.Name);
    }

    /// <summary>保存前共有だけでは実有効版を変えず、許可後の落ち着いた候補を一回だけ保存します。</summary>
    /// <returns>有効化、待機時間と非再送の検証です。</returns>
    [Fact]
    public async Task DefaultIsExplicitAndEnabledPolicyAppliesSettledDraftOnce()
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        DraftView draft = await fixture.EditAsync("draft");
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        await fixture.Apply.TickAsync();
        Assert.Equal("original", (await fixture.Store.GetAsync(draft.WorkflowId))!.Definition.Name);
        fixture.Policy.Enabled = true;
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await fixture.Apply.TickAsync();
        Assert.Equal(1, fixture.Activations);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1600));
        await fixture.Apply.TickAsync();
        Assert.Equal("draft", (await fixture.Store.GetAsync(draft.WorkflowId))!.Definition.Name);
        Assert.Equal(2, fixture.Activations);
        int snapshots = (await fixture.Repository.ListAsync("snapshots")).Count;
        for (int count = 0; count < 5; count++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
            await fixture.Apply.TickAsync();
        }
        Assert.Equal(snapshots, (await fixture.Repository.ListAsync("snapshots")).Count);
        Assert.Equal(2, fixture.Activations);
    }

    /// <summary>真の競合と不正なノード定義を、共有しているだけで実運用へ流しません。</summary>
    /// <returns>保存と実反映が維持されることです。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictedOrInvalidDraftDoesNotReplaceTheSavedWorkflow(bool invalid)
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        DraftView original = await fixture.Collaboration.GetDraftAsync("flow") ?? throw new InvalidOperationException();
        WorkflowDefinition edited = original.Definition with { Name = "mine" };
        if (invalid)
        {
            edited = edited with { Nodes = [edited.Nodes[0] with { Type = "missing.type" }] };
        }
        await fixture.Collaboration.ApplyChangesAsync(DraftAutoApplyFixture.Change(original, edited));
        if (!invalid)
        {
            await fixture.Collaboration.ApplyChangesAsync(DraftAutoApplyFixture.Change(original, original.Definition with { Name = "other" }));
        }
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.Apply.TickAsync();
        Assert.Equal("original", (await fixture.Store.GetAsync("flow"))!.Definition.Name);
        Assert.Equal(1, fixture.Activations);
        if (invalid)
        {
            WorkflowSaveResult? result = await fixture.Apply.ReadResultAsync("flow");
            Assert.NotNull(result);
            Assert.NotEmpty(result.Validation);
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
            await fixture.Apply.TickAsync();
            Assert.Equal(result.OperationId, (await fixture.Apply.ReadResultAsync("flow"))!.OperationId);
        }
    }

    /// <summary>反映結果不明を同じ候補の新しい操作へ作り直しません。</summary>
    /// <returns>監視の再作成後も反映回数が増えないことです。</returns>
    [Fact]
    public async Task UnknownActivationIsNotRetriedByAnotherWorkerLifetime()
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        fixture.UnknownActivation = true;
        await fixture.EditAsync("uncertain");
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.Apply.TickAsync();
        WorkflowSaveResult? result = await fixture.Apply.ReadResultAsync("flow");
        Assert.Equal(EOutcome.Unknown, result!.Activation.Outcome);
        DraftAutoApply restarted = fixture.CreateApply();
        await restarted.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await restarted.TickAsync();
        Assert.Equal(2, fixture.Activations);
        Assert.Equal(EOutcome.Unknown, (await fixture.Store.GetSaveOperationAsync(result.OperationId))!.Activation.Outcome);
    }

    /// <summary>保存済みWFの最後のノード削除も、有効な変更として反映できます。</summary>
    /// <returns>空の既存WFの保存です。</returns>
    [Fact]
    public async Task RemovingTheLastNodeFromASavedWorkflowIsApplied()
    {
        DraftAutoApplyFixture fixture = new();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = fixture.ConfigureAwait(false);
        await fixture.StartAsync();
        fixture.Policy.Enabled = true;
        DraftView view = (await fixture.Collaboration.GetDraftAsync("flow"))!;
        await fixture.Collaboration.ApplyChangesAsync(DraftAutoApplyFixture.Change(view, view.Definition with { Nodes = [] }));
        await fixture.Apply.TickAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.Apply.TickAsync();
        Assert.Empty((await fixture.Store.GetAsync("flow"))!.Definition.Nodes);
    }
}
