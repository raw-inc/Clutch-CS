using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Workflow;
using ReArtWord.Contents.BackgroundService.Runtime.Cluster;
using ReArtWord.Contents.BackgroundService.Runtime.Execution;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Runtime.Workflows.Compilation;

namespace ReArtWord.Contents.BackgroundService.Runtime.Workflows.Sources;

/// <summary>自動開始した待ち受けの継続を、新たな開始や実行先の決定とは分けて判定します。</summary>
public sealed class AutomaticSourceHandoff
{
    private readonly SourceSupervisor supervisor;
    private readonly NodeRegistry registry;
    private readonly IPeerDirectory peers;
    private readonly IReadOnlyDictionary<(string Workflow, string Node), SourceSession> sessions;

    /// <summary>終了履歴ではなく、現在のセッションを参照します。</summary>
    internal AutomaticSourceHandoff(SourceSupervisor supervisor, NodeRegistry registry, IPeerDirectory peers,
        IReadOnlyDictionary<(string Workflow, string Node), SourceSession> sessions)
    {
        this.supervisor = supervisor;
        this.registry = registry;
        this.peers = peers;
        this.sessions = sessions;
    }

    /// <summary>担当を再確認している間も受信を続けるセッションを照合します。</summary>
    public Func<string, string, Guid, bool>? ContinueListening
    {
        get; set;
    }

    /// <summary>担当以外の競合は、受信を継続する場合も通常どおり確認します。</summary>
    public Func<string, NodeDefinition, string?>? DependencyCheck
    {
        get; set;
    }

    /// <summary>開始要求の受理ではなく、現在の有効版で入力を受け付けていることを確認します。</summary>
    /// <returns>同じ選択条件で自動開始した待ち受けの ID。確認できなければ null です。</returns>
    public Guid? ListeningSession(CompiledWorkflow plan, NodeDefinition node)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(node);
        if (sessions.TryGetValue((plan.Definition.Id, node.Id), out SourceSession? session) && IsCurrent(session, plan, node))
        {
            return session.Request.Id;
        }
        return null;
    }

    /// <summary>担当確認中の既存セッションに限り、次の一件を受け付けます。</summary>
    /// <returns>引き継ぎ中の受信を継続できるかどうかです。</returns>
    internal bool Continuing(SourceSession session, CompiledWorkflow plan, NodeDefinition node)
        => !plan.Definition.WaitForListenerAssignmentOnRejoin && IsCurrent(session, plan, node)
            && ContinueListening?.Invoke(plan.Definition.Id, node.Id, session.Request.Id) == true;

    /// <summary>手動開始・停止済み・選択変更前のセッションに継続許可を流用しません。</summary>
    /// <returns>有効な自動入力が現在も受信中なら true です。</returns>
    private bool IsCurrent(SourceSession session, CompiledWorkflow plan, NodeDefinition node)
        => session.AutomaticChoiceRevision is not null && session.IsListening(plan.PcSelectionRevisions?.GetValueOrDefault(node.Id))
            && ReferenceEquals(supervisor.GetEffective(plan.Definition.Id), plan)
            && SourceSelection.CanStartAutomatically(plan) && SourceSelection.Automatic(plan, node, registry.Find(node.Type));

    /// <summary>開始時は従来どおりすべての依存関係を確認します。</summary>
    /// <returns>入力を受け付けられない場合はその理由です。</returns>
    internal string? AdmissionProblem(string workflowId, NodeDefinition node, NodeDescriptor descriptor, bool continuing)
    {
        Func<string, NodeDefinition, string?>? check = continuing ? DependencyCheck ?? supervisor.DependencyCheck
                                                                  : supervisor.DependencyCheck;
        return DetachedOperationPolicy.GetSourceProblem(peers, check, supervisor.DetachedOptions, workflowId, node, descriptor);
    }
}
