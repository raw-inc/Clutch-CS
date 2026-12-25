using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management.Discovery;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>管理 CLI、ClientHost、CoreService の各プロセスをループバックで接続します。</summary>
public sealed class CommandLineInspectionTests
{
    /// <summary>CLI の終了コードと照会対象を、実際に Core が返す応答で検証します。</summary>
    /// <returns>一時クラスターでの影響確認、予約一覧、保持設定と構文検査の確認です。</returns>
    [Fact]
    public async Task InspectSavedWorkflowAndConfigurationAsync()
    {
        string cluster = Guid.NewGuid().ToString("N");
        int port = CorePeer.AvailablePort();
        CorePeer peer = new(cluster, "a", port, true);
        await using ConfiguredAsyncDisposable peerLifetime = peer.ConfigureAwait(true);
        ClientHostProcess client = new(Path.Combine(peer.DirectoryPath, "client"));
        await using ConfiguredAsyncDisposable clientLifetime = client.ConfigureAwait(true);
        await peer.StartAsync().ConfigureAwait(true);
        await CorePeer.WaitAsync(async token => (await peer.GetAsync<JsonElement>("health", token).ConfigureAwait(true)).GetProperty("ready").GetBoolean()).ConfigureAwait(true);
        await client.StartAsync().ConfigureAwait(true);
        ClientNetworkBinding binding = new(peer.InterfaceId, "127.0.0.1", "127.255.255.255", port);
        using (HttpResponseMessage configured = await client.SendAsync(HttpMethod.Post, "client/network", binding).ConfigureAwait(true))
        {
            configured.EnsureSuccessStatusCode();
        }
        await CorePeer.WaitAsync(async token =>
        {
            using HttpResponseMessage response = await client.SendAsync(HttpMethod.Get, "client/clusters", cancellationToken: token).ConfigureAwait(true);
            DiscoveredCluster[]? clusters = await response.Content.ReadFromJsonAsync<DiscoveredCluster[]>(ClientObservationJson.Options, token).ConfigureAwait(true);
            return clusters?.Any(item => string.Equals(item.ClusterId, cluster, StringComparison.Ordinal) && item.Peers.Count == 1) == true;
        }).ConfigureAwait(true);

        WorkflowDefinition definition = new("demo-42", "Demo", [new("pass", "control.pass", JsonSerializer.SerializeToElement(new { }),
            new Dictionary<string, NodeValue>(StringComparer.Ordinal) { ["value"] = NodeValue.FromObject(1) })], [], Enabled: true);
        WorkflowSaveResult saved = await peer.PostAsync<WorkflowSaveResult>("workflows.save", new WorkflowSaveRequest(Guid.NewGuid(), definition, null)).ConfigureAwait(true);
        Assert.Equal(EOutcome.Succeeded, saved.Activation.Outcome);
        JsonElement page = await InspectAsync(client, cluster, ["workflow", "list"]).ConfigureAwait(true);
        Assert.Contains(page.GetProperty("entries").EnumerateArray(), item => string.Equals(item.GetProperty("id").GetString(), definition.Id, StringComparison.Ordinal));
        JsonElement impact = await InspectAsync(client, cluster, ["workflow", "impact", "--id", definition.Id]).ConfigureAwait(true);
        ConfigurationImpactPreview preview = impact.Deserialize<ConfigurationImpactPreview>(ContractJson.Options)!;
        Assert.Equal(definition.Id, preview.TargetId);
        Assert.Equal(saved.Revision, preview.SavedRevision);
        Assert.NotEmpty(preview.Token);
        JsonElement configuration = await InspectAsync(client, cluster, ["configuration", "impact"]).ConfigureAwait(true);
        Assert.Equal("cluster-operational", configuration.GetProperty("targetId").GetString());
        Assert.Empty((await InspectAsync(client, cluster, ["update", "schedules"]).ConfigureAwait(true)).EnumerateArray());
        JsonElement retention = await InspectAsync(client, cluster, ["log", "retention"]).ConfigureAwait(true);
        Assert.Equal(configuration.GetProperty("savedRevision").GetString(), retention.GetProperty("configuration").GetProperty("saved").GetProperty("revision").GetString());
        string path = Path.Combine(peer.DirectoryPath, "syntax.json");
        await File.WriteAllTextAsync(path, """{"language":"csharp","code":"return 42;","syntaxOnly":true}""").ConfigureAwait(true);
        JsonElement analysis = await InspectAsync(client, cluster, ["script", "analyze", "--body", path]).ConfigureAwait(true);
        Assert.Empty(analysis.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, analysis.GetProperty("contract").ValueKind);
    }

    /// <summary>一時クラスターのピアに照会し、標準出力と実際の終了コードを照合します。</summary>
    /// <returns>HTTP 応答の本文です。</returns>
    private static async Task<JsonElement> InspectAsync(ClientHostProcess client, string cluster, string[] command)
    {
        (int code, string output, string error) = await ManagementCliProcess.RunAsync(client.Address.AbsoluteUri, ["--cluster", cluster, "--peer", "a", .. command]).ConfigureAwait(true);
        Assert.True(code == 0, string.Join(' ', command) + ": " + output + error);
        JsonElement envelope = JsonSerializer.Deserialize<JsonElement>(output);
        Assert.Equal(code, envelope.GetProperty("exitCode").GetInt32());
        Assert.Equal(200, envelope.GetProperty("httpStatus").GetInt32());
        return envelope.GetProperty("response");
    }
}
