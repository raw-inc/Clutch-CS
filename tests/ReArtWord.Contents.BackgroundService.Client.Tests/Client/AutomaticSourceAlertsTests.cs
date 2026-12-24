using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Client.Management;
using ReArtWord.Contents.BackgroundService.Client.Operations.Execution;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Overview;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>自動待ち受けの未成立を、実行中のセッションや過去の終了結果と分けて確認します。</summary>
public sealed class AutomaticSourceAlertsTests
{
    /// <summary>開始前でも対象と理由を表示し、存在しないセッションの停止操作は表示しません。</summary>
    /// <returns>新旧 Core の状態を読み取って描画した内容です。</returns>
    [Theory]
    [InlineData("ja", "自動開始 ON・待ち受け未確認", "担当 PC の記録が競合しています。")]
    [InlineData("en", "Auto-start on · Listening not confirmed", "Conflicting assignments have not been resolved.")]
    public async Task DashboardShowsTheAffectedNodeWithoutOfferingStopAsync(string language, string state, string reason)
    {
        JsonObject status = Status("peer-a", Guid.NewGuid(), []);
        status["automaticSourceProblems"] = JsonSerializer.SerializeToNode(new[] { new { workflowId = "show&control", nodeId = "receive", reasonCode = "source.assignmentConflict" } });
        ServiceStatus current = ManagementApi.ReadResponse<ServiceStatus>(JsonSerializer.SerializeToElement(status))!;
        Assert.Equal(EPeerStatus.Ready, current.Status);
        Assert.Empty(current.Sources);
        string html = await RenderAsync(current, language).ConfigureAwait(true);
        Assert.Contains(state, html, StringComparison.Ordinal);
        Assert.Contains(reason, html, StringComparison.Ordinal);
        Assert.Contains("peer-a", html, StringComparison.Ordinal);
        Assert.Contains("/editor?workflow=show%26control", html, StringComparison.Ordinal);
        Assert.Contains("receive", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", html, StringComparison.Ordinal);
        status.Remove("automaticSourceProblems");
        ServiceStatus legacy = ManagementApi.ReadResponse<ServiceStatus>(JsonSerializer.SerializeToElement(status))!;
        Assert.Null(legacy.AutomaticSourceProblems);
        Assert.Empty((await RenderAsync(legacy, language).ConfigureAwait(true)).Trim());
    }

    /// <summary>再参加後の担当確認待ちは、保存先の障害や候補の競合とは別に表示します。</summary>
    /// <returns>対象の入力と担当確認の理由を日英両方で確認します。</returns>
    [Theory]
    [InlineData("ja", "参加中の Peer で担当 PC を確認しています。")]
    [InlineData("en", "Waiting for the current peers to confirm the listening PC.")]
    public async Task DashboardExplainsWhyMembershipIsBeingCheckedAsync(string language, string message)
    {
        JsonObject status = Status("peer-a", Guid.NewGuid(), []);
        status["automaticSourceProblems"] = JsonSerializer.SerializeToNode(new[] { new { workflowId = "show", nodeId = "receive", reasonCode = "source.assignmentMembership" } });
        ServiceStatus current = ManagementApi.ReadResponse<ServiceStatus>(JsonSerializer.SerializeToElement(status))!;
        string html = await RenderAsync(current, language);
        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.Contains("receive", html, StringComparison.Ordinal);
        Assert.Contains("source.assignmentMembership", html, StringComparison.Ordinal);
    }

    /// <summary>担当の再確認中に受信を続けている入力を、未受信と表示しません。</summary>
    /// <returns>停止と重複の可能性を区別できる日英の表示です。</returns>
    [Theory]
    [InlineData("ja", "受信を続けています", "待ち受け未確認")]
    [InlineData("en", "Still listening", "Listening not confirmed")]
    public async Task DistinguishesOverlapFromMissingListenerAsync(string language, string message, string missing)
    {
        JsonObject status = Status("a", Guid.NewGuid(), []);
        status["automaticSourceProblems"] = JsonSerializer.SerializeToNode(new[] { new { workflowId = "show", nodeId = "input", reasonCode = "source.handoffListening" } });
        string html = await RenderAsync(ManagementApi.ReadResponse<ServiceStatus>(JsonSerializer.SerializeToElement(status))!, language);
        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.DoesNotContain(missing, html, StringComparison.Ordinal);
    }

    /// <summary>複数 Peer から同じ問題が届いたときも、正常終了の履歴で打ち消さず、回復後に解除します。</summary>
    /// <returns>Dashboard のキャッシュを経由して該当するクラスタ・ノードだけに反映した結果です。</returns>
    [Fact]
    public async Task EditorKeepsTheCurrentProblemSeparateFromSessionHistoryAsync()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string[] identifiers = ["a", "b"];
        PeerInfo[] peers = identifiers.Select(id => new PeerInfo(id, Guid.NewGuid(), "host-" + id, "127.0.0.1", 47740, EPeerStatus.Ready, 1, now, now)).ToArray();
        AutomaticSourceProblem[] problems = [new("show", "receiver", "source.assignmentUnconfirmed")];
        string? failure = null;
        using ClientHttpHandler handler = new((request, _) =>
        {
            Assert.Equal("/client/dashboard/batch", request.RequestUri!.AbsolutePath);
            DashboardPeerSnapshot[] snapshots = peers.Select(peer =>
            {
                JsonObject status = Status(peer.PeerId, peer.InstanceId, [new SourceView("show", "receiver", new(ESourceState.Completed), PeerId: peer.PeerId)]);
                status["automaticSourceProblems"] = JsonSerializer.SerializeToNode(problems, ContractJson.Options);
                return new DashboardPeerSnapshot("one", peer, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(status), null, [], Problem: failure) { ConfirmationAgeTicks = 0 };
            }).ToArray();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(snapshots, options: ContractJson.Options) });
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("http://localhost") };
        ManagementApi api = new(http) { SelectedClusterId = "one", SelectedPeerId = "a" };
        EditorDiagnostics diagnostics = new();
        await new EditorRuntimeDiagnostics(api, diagnostics).RefreshAsync("one", peers).ConfigureAwait(true);
        ValidationIssue issue = Assert.Single(diagnostics.Issues("one", "show"));
        Assert.Equal("source.assignmentUnconfirmed", issue.Code);
        Assert.Equal("receiver", issue.NodeId);
        Assert.Empty(diagnostics.Issues("two", "show"));
        Assert.Empty(diagnostics.Issues("one", "other"));
        problems = [];
        failure = "unavailable";
        await new EditorRuntimeDiagnostics(api, diagnostics).RefreshAsync("one", peers).ConfigureAwait(true);
        Assert.Equal(issue, Assert.Single(diagnostics.Issues("one", "show")));
        failure = null;
        await new EditorRuntimeDiagnostics(api, diagnostics).RefreshAsync("one", peers).ConfigureAwait(true);
        Assert.Empty(diagnostics.Issues("one", "show"));
    }

    /// <summary>従来の Core が返す必須項目を用意します。</summary>
    /// <returns>診断欄の有無を切り替えられる管理状態です。</returns>
    private static JsonObject Status(string peerId, Guid instanceId, SourceView[] sources) => new()
    {
        ["peerId"] = peerId, ["instanceId"] = instanceId, ["status"] = "ready", ["coordinator"] = "a",
        ["sources"] = JsonSerializer.SerializeToNode(sources, ContractJson.Options), ["peers"] = new JsonArray(),
        ["runningNodes"] = new JsonArray(), ["startupProblem"] = null, ["maintenance"] = new JsonObject(),
    };

    /// <summary>ブラウザー設定の表示言語で警告欄を描画します。</summary>
    /// <returns>利用者に表示する内容です。</returns>
    private static async Task<string> RenderAsync(ServiceStatus status, string language)
    {
        BrowserTestRuntime js = new();
        UiText ui = new(new(js));
        await ui.ChangeAsync(language).ConfigureAwait(true);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(js);
        services.AddSingleton(ui);
        using ServiceProvider provider = services.BuildServiceProvider();
        HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        await using ConfiguredAsyncDisposable lifetime = renderer.ConfigureAwait(true);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Dictionary<string, object?> parameters = new(StringComparer.Ordinal)
            {
                [nameof(AutomaticSourceAlerts.Problems)] = status.AutomaticSourceProblems ?? [],
                [nameof(AutomaticSourceAlerts.PeerId)] = status.PeerId,
            };

            HtmlRootComponent component = await renderer.RenderComponentAsync<AutomaticSourceAlerts>(ParameterView.FromDictionary(parameters)).ConfigureAwait(true);
            return WebUtility.HtmlDecode(component.ToHtmlString());
        }).ConfigureAwait(true);
    }
}
