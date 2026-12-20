using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Editing;
using ReArtWord.Contents.BackgroundService.Contracts.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration.Workflows;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Configuration;

/// <summary>保存とスナップショット操作で再送時の段階結果を共用します。</summary>
internal sealed class ConfigurationOperationJournal(IDurableRepository repository)
{
    /// <summary>明示反映の元要求と結果を保持し、再送で比較・反映をやり直しません。</summary>
    /// <returns>元の結果、または元IDで照会する必要がある確認不能です。</returns>
    internal async Task<ConfigurationPhaseResult> ActivateAsync(ActivationRequest request, Func<ActivationRequest, CancellationToken, Task<ConfigurationPhaseResult>> apply,
        CancellationToken cancellationToken = default){
        using DerivedIdentityScope identities = new(EDerivedIdFormat.Uuid8);
        string kind = "workflow-activate";
        try
        {
            ConfigurationOperation? existing = await ReadAsync(kind, request.OperationId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!string.Equals(existing.Fingerprint, ContractJson.Hash(request), StringComparison.Ordinal))
                {
                    return new(EOutcome.NotExecuted, "Activation.OperationMismatch");
                }
                return existing.Result?.Deserialize<ConfigurationPhaseResult>() ?? new(EOutcome.Unknown, "Activation.InProgress");
            }
            if (!await BeginAsync(kind, request.OperationId, request, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return new(EOutcome.Unknown, "Activation.BeginUnconfirmed");
            }
            ConfigurationPhaseResult result = await apply(request, cancellationToken).ConfigureAwait(false);
            await CompleteAsync(kind, request.OperationId, result, CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Data.Common.DbException or OperationCanceledException)
        {
            return new(EOutcome.Unknown, "Activation.ResultUnconfirmed");
        }
    }

    /// <summary>保存または離脱統合の元結果を読みます。</summary>
    /// <returns>保存段階の記録です。</returns>
    public async Task<WorkflowSaveResult?> ReadSaveAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        ConfigurationOperation? operation = await ReadAsync("save", operationId, cancellationToken).ConfigureAwait(false);
        if (operation is null)
        {
            operation = await ReadAsync("detached.resolve", operationId, cancellationToken).ConfigureAwait(false);
            if (operation is null)
            {
                return null;
            }
            return operation.Result?.Deserialize<WorkflowMergeResult>()?.Save ?? WorkflowStore.UnknownSave(operationId, EOutcome.Unknown, "Detached.OriginalResolutionUnknown");
        }
        return operation.Result?.Deserialize<WorkflowSaveResult>() ?? WorkflowStore.UnknownSave(operationId, EOutcome.Unknown, "Workflow.OperationIncomplete");
    }

    /// <summary>実施済み操作の条件と結果を読みます。</summary>
    /// <returns>操作記録。</returns>
    public async Task<ConfigurationOperation?> ReadAsync(string kind, Guid id, CancellationToken cancellationToken = default)
    {
        DurableEntry? entry = await repository.ReadAsync("cluster:configuration-operations:" + kind, id.ToString("N"), cancellationToken).ConfigureAwait(false);
        ConfigurationOperation? operation = entry?.Value?.Json.Deserialize<ConfigurationOperation>();
        return operation is null ? null
                                 : ConfigurationIdentityContext.Read(operation);
    }

    /// <summary>開始記録が見つからない場合に、期限整理された操作を未実行と区別します。</summary>
    /// <returns>指定した操作の保存キーがすでに整理されたかどうかです。</returns>
    internal ValueTask<bool> IsRetiredAsync(string kind, Guid id, CancellationToken cancellationToken = default)
        => repository.IsHistoryRetiredAsync("cluster:configuration-operations:" + kind, id.ToString("N"), cancellationToken);

    /// <summary>一度だけ操作開始と固定条件を保存します。</summary>
    /// <returns>開始記録を作成できたか。</returns>
    public async Task<bool> BeginAsync<T>(string kind, Guid id, T request, JsonElement? context = null, CancellationToken cancellationToken = default)
    {
        ConfigurationOperation operation = new(ContractJson.Hash(request), DateTimeOffset.UtcNow,
            ConfigurationIdentityContext.Write(context, DerivedIdentityScope.Current), null);
        DurableReceipt receipt = await repository.ApplyBatchAsync(WorkflowStore.PhaseId(id, kind + ".begin"), [new DurableMutation("cluster:configuration-operations:" + kind, id.ToString("N"), null, NodeValue.FromObject(operation))], cancellationToken).ConfigureAwait(false);
        return receipt.Outcome == EOutcome.Succeeded;
    }

    /// <summary>操作の既知結果を開始記録と同じ項目へ保存します。</summary>
    /// <returns>記録完了。</returns>
    public Task CompleteAsync<T>(string kind, Guid id, T result, CancellationToken cancellationToken = default)
        => CompleteAsync(kind, id, result, null, cancellationToken);

    /// <summary>確定後に不要になる作業用の本文を、結果を保存する取引で取り除きます。</summary>
    /// <returns>完了時の固定条件と結果の保存です。固定条件の指定がない場合は開始時の記録を維持します。</returns>
    internal async Task CompleteAsync<T>(string kind, Guid id, T result, JsonElement? completedContext, CancellationToken cancellationToken = default)
    {
        string scope = "cluster:configuration-operations:" + kind;
        DurableEntry? entry = await repository.ReadAsync(scope, id.ToString("N"), cancellationToken).ConfigureAwait(false);
        ConfigurationOperation? operation = entry?.Value?.Json.Deserialize<ConfigurationOperation>();
        if (operation is null)
        {
            throw new InvalidDataException("操作の開始記録がありません。");
        }
        if (completedContext.HasValue)
        {
            operation = operation with { Context = ConfigurationIdentityContext.Write(completedContext, ConfigurationIdentityContext.Read(operation).IdentityFormat) };
        }
        DurableReceipt receipt = await repository.ApplyBatchAsync(OperationIdentity.Create(shared: false), [new DurableMutation(scope, id.ToString("N"), entry!.Version, NodeValue.FromObject(operation with { Result = JsonSerializer.SerializeToElement(result) }))], cancellationToken).ConfigureAwait(false);
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            throw new InvalidDataException("操作結果を保存できません。");
        }
    }
}
