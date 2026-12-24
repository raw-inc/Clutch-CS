using ReArtWord.Contents.BackgroundService.ClientHost;
using ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Client.Tests.Management;

/// <summary>CLI の一括実行で、元の対象・所有者と操作 ID の対応を維持します。</summary>
public sealed class TerminalOperationTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("terminal-commands-").FullName;

    /// <summary>他の対象の失敗が確定していても、最後の結果が届くまでは全体を確定しません。</summary>
    [Fact]
    public void UnknownTakesPrecedenceOverConfirmedFailure()
    {
        TerminalLedger ledger = Create();
        TerminalTarget[] targets = [Target("left"), Target("right")];
        TerminalCommand preview = new("preview", "stage", [], true, [], "user", new("check", [], null, false, false, null));
        TerminalPlan plan = ledger.Prepare(preview, "operator", targets);
        TerminalCommand command = new("start", "stage", [], false, [], "user", PlanId: plan.Id, OperationId: Guid.NewGuid());
        (TerminalOperation operation, _) = ledger.Accept(command, "operator", targets);
        TerminalResult first = operation.Steps[0].Row(new("failed", 7, "", "bad"));
        TerminalStep second = operation.Steps[1];
        TerminalReply unknown = operation.Report([first, second.Row(new("unknown"))]);
        Assert.Equal(5, unknown.Code);
        Assert.Equal(1, unknown.Data.GetProperty("summary").GetProperty("unknown").GetInt32());
        Assert.Equal(7, unknown.Data.GetProperty("results")[0].GetProperty("processExitCode").GetInt32());
        TerminalReply confirmed = operation.Report([first, second.Row(new("succeeded", 0, "2.4.0", ""))]);
        Assert.Equal(4, confirmed.Code);
        Assert.Equal(1, confirmed.Data.GetProperty("summary").GetProperty("failed").GetInt32());
        Assert.Equal(1, confirmed.Data.GetProperty("summary").GetProperty("succeeded").GetInt32());
    }

    /// <summary>同一予約を二重に開始しても、消費済みの計画に新たな操作 ID を割り当てません。</summary>
    [Fact]
    public void RecoveredPlanKeepsActorClusterAndOriginalIds()
    {
        TerminalLedger ledger = Create();
        TerminalCommand preview = new("preview", "stage", [], true, [], "user", new("version", ["private-test-argument"], null, false, false, null));
        TerminalTarget[] targets = [Target("left"), Target("right")];
        TerminalPlan plan = ledger.Prepare(preview, "operator", targets);
        Guid id = Guid.NewGuid();
        TerminalCommand start = new("start", "stage", [], false, [], "user", PlanId: plan.Id, OperationId: id);
        Assert.Throws<UnauthorizedAccessException>(() => ledger.Plan(start, "other"));
        Assert.Throws<UnauthorizedAccessException>(() => ledger.Plan(start with { Cluster = "elsewhere" }, "operator"));
        (TerminalOperation accepted, bool owner) = ledger.Accept(start, "operator", targets);
        Assert.True(owner);
        TerminalStep sent = accepted.Steps[0] with { Sent = true };
        ledger.Save(accepted, 0, sent);
        TerminalLedger afterRestart = Create();
        TerminalCommand duplicate = start with { OperationId = Guid.NewGuid() };
        TerminalOperation original = Assert.IsType<TerminalOperation>(afterRestart.Existing(duplicate, "operator"));
        Assert.Equal(id, original.OperationId);
        Assert.Equal(sent.Key, original.Steps[0].Key);
        Assert.True(original.Steps[0].Sent);
        Assert.False(original.Steps[1].Sent);
        Assert.False(afterRestart.Lookup(id, "stage", "operator").Active);
        Assert.Throws<ArgumentException>(() => afterRestart.Existing(start with { PlanId = Guid.NewGuid() }, "operator"));
        Assert.Throws<UnauthorizedAccessException>(() => afterRestart.Lookup(id, "stage", "other"));
        Assert.Throws<UnauthorizedAccessException>(() => afterRestart.Lookup(id, "other", "operator"));
        string file = Assert.Single(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories));
        Assert.DoesNotContain("private-test-argument", File.ReadAllText(file), StringComparison.Ordinal);
    }

    /// <summary>壊れた保存記録を未受付と読み替えて再実行しません。</summary>
    [Fact]
    public void CorruptAcceptanceDoesNotPermitAnotherDispatch()
    {
        TerminalCommand request = new("exec", "stage", ["left"], false, [], "user", new("app", [], null, false, false, null), OperationId: Guid.NewGuid());
        TerminalTarget[] targets = [Target("left")];
        TerminalLedger ledger = Create();
        _ = ledger.Accept(request, "operator", targets);
        string file = Assert.Single(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, "{");
        Assert.Throws<System.Text.Json.JsonException>(() => Create().Accept(request, "operator", targets));
        Assert.Equal("{", File.ReadAllText(file));
    }

    /// <summary>試験固有の状態フォルダーに接続します。</summary>
    /// <returns>新たな ClientHost の受付状態です。</returns>
    private TerminalLedger Create() => new(new ClientHostOptions(new Uri("http://127.0.0.1:5081/"), directory));

    /// <summary>同じピア名でも実体 ID は起動ごとに異なります。</summary>
    /// <returns>一つの操作へ固定する対象です。</returns>
    private static TerminalTarget Target(string peer)
        => new("stage", peer, peer, Guid.NewGuid(), "loopback", DateTimeOffset.UtcNow, "Ready", null, new("test", "1", "user", false));

    /// <summary>専用の試験記録だけを削除します。</summary>
    public void Dispose() => Directory.Delete(directory, true);
}
