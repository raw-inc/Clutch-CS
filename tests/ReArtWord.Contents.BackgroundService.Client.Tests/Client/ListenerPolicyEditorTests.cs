using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Diagnostics;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Documents;
using ReArtWord.Contents.BackgroundService.Client.WorkflowEditor.Inspection;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Client;

/// <summary>再合流時の受信方針はブラウザー全体ではなく編集中の WF に保存します。</summary>
public sealed class ListenerPolicyEditorTests
{
    /// <summary>既定の選択、停止を選んだ後の影響説明、元に戻す操作を実際の編集画面で確認します。</summary>
    /// <returns>日本語・英語の表示と草稿に保存された値の照合結果です。</returns>
    [Theory]
    [InlineData("ja", "複数の PC が同じ信号", "担当を確認中の入力は受信できません")]
    [InlineData("en", "more than one PC", "Inputs are missed")]
    public async Task RejoinPolicyIsUndoableAsync(string language, string overlap, string pause)
    {
        BrowserTestRuntime script = new();
        UiText ui = new(new(script));
        await ui.ChangeAsync(language);
        EditorDocument model = new(new(script));
        WorkflowDefinition document = new("show", "Show", [], [], Enabled: true);
        await model.LoadAsync(new(document, "base", DateTimeOffset.UtcNow, EActivationPolicy.Auto));
        InspectorActivator activator = new();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(script);
        services.AddSingleton<IComponentActivator>(activator);
        services.AddSingleton(model);
        services.AddSingleton(ui);
        services.AddSingleton<EditorPresentationCache>();
        using ServiceProvider provider = services.BuildServiceProvider();
        HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        await using ConfiguredAsyncDisposable lifetime = renderer.ConfigureAwait(true);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent view = await renderer.RenderComponentAsync<WorkflowInspector>().ConfigureAwait(true);
            string initial = WebUtility.HtmlDecode(view.ToHtmlString());
            AssertSelected(initial, "continue");
            Assert.Contains(overlap, initial, StringComparison.Ordinal);
            WorkflowInspector inspector = Assert.IsType<WorkflowInspector>(activator.Component);
            await ((IHandleEvent)inspector).HandleEventAsync(new EventCallbackWorkItem((Action)(() => Select(inspector, "pause"))), null).ConfigureAwait(true);
            string changed = WebUtility.HtmlDecode(view.ToHtmlString());
            AssertSelected(changed, "pause");
            Assert.Contains(pause, changed, StringComparison.Ordinal);
            Assert.True(model.Draft.Document.WaitForListenerAssignmentOnRejoin);
            Assert.True(model.Draft.Document.Enabled);
            Assert.False(document.WaitForListenerAssignmentOnRejoin);
            model.Undo();
            Assert.False(model.Draft.Document.WaitForListenerAssignmentOnRejoin);
        });
    }

    /// <summary>Razor が追加する属性の位置や順序に依存せず、選択された項目を確認します。</summary>
    private static void AssertSelected(string html, string expected)
    {
        string[] options = Regex.Matches(html, "<option\\b[^>]*>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            .Select(item => item.Value).Where(item => item.Contains("value=\"pause\"", StringComparison.Ordinal)
                || item.Contains("value=\"continue\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, options.Length);
        string chosen = Assert.Single(options, item => item.Contains(" selected", StringComparison.Ordinal));
        Assert.Contains("value=\"" + expected + "\"", chosen, StringComparison.Ordinal);
    }

    /// <summary>選択欄と同じ設定変更を適用します。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ListenerPolicy")]
    private static extern void Select(WorkflowInspector component, string value);

    /// <summary>描画済みの設定画面を使って、同じ草稿への変更を確認します。</summary>
    private sealed class InspectorActivator : IComponentActivator
    {
        internal WorkflowInspector? Component
        {
            get; private set;
        }

        /// <summary>画面の生成時にテスト対象だけを保持します。</summary>
        /// <returns>Blazor が描画に使用するコンポーネントです。</returns>
        public IComponent CreateInstance(Type componentType)
        {
            IComponent component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is WorkflowInspector inspector)
            {
                Component = inspector;
            }
            return component;
        }
    }
}
