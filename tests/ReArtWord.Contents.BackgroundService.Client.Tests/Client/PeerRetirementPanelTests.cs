using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Client.Management;
using ReArtWord.Contents.BackgroundService.Client.Pages.Overview;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>プレビューと確定に同じ対象を使い、応答を失った後の照会で退役要求を再送しないことを確認します。</summary>
public sealed class PeerRetirementPanelTests
{
    /// <summary>別の Peer を表示中でも、操作対象のクラスタの Coordinator にだけ要求します。</summary>
    /// <returns>実際のコンポーネントと管理 API の間の確認です。</returns>
    [Fact]
    public async Task OnlySubmitTheReviewedPeerAndQueryAfterResponseLossAsync()
    {
        PeerInfo offline = new("c", Guid.NewGuid(), "pc-c", "127.0.0.1", 9110, EPeerStatus.Unavailable, 1, null, DateTimeOffset.UtcNow);
        PeerInfo active = offline with { PeerId = "a", HostId = "pc-a", InstanceId = Guid.NewGuid(), Status = EPeerStatus.Ready };
        ServiceStatus status = new("b", Guid.NewGuid(), "a", EPeerStatus.Ready, [active, offline], [], [], null, JsonSerializer.SerializeToElement(new { }));
        PeerRetirementTarget expected = new("floor", "c", "pc-c", offline.InstanceId);
        List<PeerRetirementRequest> sent = [];
        using ClientHttpHandler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            Assert.Equal("floor", Assert.Single(request.Headers.GetValues("X-Contents-Cluster")));
            object value;
            switch (path)
            {
                case "/client/dashboard/status":
                    value = status;
                    break;
                case "/api/cluster/retire/preview":
                    Assert.Equal("a", Assert.Single(request.Headers.GetValues("X-Contents-Peer")));
                    Assert.Equal(expected, await request.Content!.ReadFromJsonAsync<PeerRetirementTarget>(ContractJson.Options, token).ConfigureAwait(false));
                    value = new PeerRetirementPreview(expected, "a", offline.LastSeen, ["a", "b"], [new("a", "DisabledWorkflow", "scene/pc")], "approved", null);
                    break;
                case "/api/v2/cluster/retire":
                    Assert.Equal("a", Assert.Single(request.Headers.GetValues("X-Contents-Peer")));
                    sent.Add(Assert.IsType<PeerRetirementRequest>(await request.Content!.ReadFromJsonAsync<PeerRetirementRequest>(ContractJson.Options, token).ConfigureAwait(false)));
                    return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
                default:
                    Guid operation = Assert.Single(sent).OperationId;
                    Assert.Equal("/api/cluster/retire/operations/" + operation, path);
                    Assert.Equal(HttpMethod.Get, request.Method);
                    value = new PeerRetirementResult(operation, expected, EOutcome.Succeeded);
                    break;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: ContractJson.Options) };
        });

        using HttpClient http = new(handler) { BaseAddress = new("http://localhost") };
        ManagementApi api = new(http) { SelectedClusterId = "floor", SelectedPeerId = "b" };
        ConnectionState connection = new(api);
        await connection.RefreshAsync();
        ServiceCollection services = new();
        TestActivator activator = new();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(new BrowserTestRuntime());
        services.AddSingleton(new UiText(new(new BrowserTestRuntime())));
        services.AddSingleton(api);
        services.AddSingleton(connection);
        services.AddSingleton<IComponentActivator>(activator);
        using ServiceProvider provider = services.BuildServiceProvider();
        HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable lifetime = renderer.ConfigureAwait(true);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent output = await renderer.RenderComponentAsync<PeerRetirementPanel>().ConfigureAwait(true);
            PeerRetirementPanel panel = activator.Panel!;
            Assert.Contains("c / pc-c", output.ToHtmlString(), StringComparison.Ordinal);
            Assert.DoesNotContain("a / pc-a", output.ToHtmlString(), StringComparison.Ordinal);
            Invoke(panel, "Choose", new ChangeEventArgs { Value = offline.InstanceId.ToString() });
            await ((Task)Invoke(panel, "PreviewAsync", CancellationToken.None)!).ConfigureAwait(true);
            await panel.SetParametersAsync(ParameterView.Empty).ConfigureAwait(true);
            Assert.Contains("scene/pc", output.ToHtmlString(), StringComparison.Ordinal);
            await ((Task)Invoke(panel, "SubmitAsync", CancellationToken.None)!).ConfigureAwait(true);
            Assert.Empty(sent);
            typeof(PeerRetirementPanel).GetField("typed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(panel, "c");
            await ((Task)Invoke(panel, "SubmitAsync", CancellationToken.None)!).ConfigureAwait(true);
            await panel.SetParametersAsync(ParameterView.Empty).ConfigureAwait(true);
            PeerRetirementRequest command = Assert.Single(sent);
            Assert.Equal("approved", command.Confirmation);
            Assert.Equal(expected, command.Target);
            Assert.Contains(command.OperationId.ToString(), output.ToHtmlString(), StringComparison.Ordinal);
            await ((Task)Invoke(panel, "QueryAsync", CancellationToken.None)!).ConfigureAwait(true);
            await panel.SetParametersAsync(ParameterView.Empty).ConfigureAwait(true);
            Assert.Contains("Succeeded", output.ToHtmlString(), StringComparison.Ordinal);
            Assert.Single(sent);
            Assert.Equal("b", api.SelectedPeerId);
        }).ConfigureAwait(true);
    }

    /// <summary>実際に描画したパネルのイベント処理を呼びます。</summary>
    /// <returns>イベント処理の戻り値です。</returns>
    private static object? Invoke(PeerRetirementPanel panel, string method, object argument)
        => typeof(PeerRetirementPanel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, [argument]);

    /// <summary>描画したパネルを取得します。</summary>
    private sealed class TestActivator : IComponentActivator
    {
        internal PeerRetirementPanel? Panel
        {
            get; private set;
        }

        /// <summary>通常の Razor コンポーネントを生成します。</summary>
        /// <returns>描画するインスタンスです。</returns>
        public IComponent CreateInstance(Type componentType)
        {
            IComponent component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is PeerRetirementPanel panel)
            {
                Panel = panel;
            }
            return component;
        }
    }
}
