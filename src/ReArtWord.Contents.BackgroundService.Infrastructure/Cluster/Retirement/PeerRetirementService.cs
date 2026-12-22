using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Replication;
using ReArtWord.Contents.BackgroundService.Infrastructure.Configuration;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Retirement;

/// <summary>Coordinator が、到達不能な Peer の退役だけを現在の参加者に共有します。</summary>
public sealed class PeerRetirementService
{
    private static string Kind => "membership.retire";
    private readonly PeerRetirementSurvey survey;
    private readonly PeerRetirementLedger ledger;
    private readonly ClusterReplication replication;
    private readonly ConfigurationOperationJournal journal;
    private readonly IDurableRepository repository;
    private int accepting;

    /// <summary>稼働中の Peer の確認と、元操作の永続照会を接続します。</summary>
    internal PeerRetirementService(PeerCluster cluster, IDurableRepository repository, PeerRetirementLedger ledger, ClusterReplication replication, ClusterOptions options)
    {
        this.repository = repository;
        this.ledger = ledger;
        this.replication = replication;
        journal = new(repository);
        survey = new(cluster, repository, options);
    }

    /// <summary>電源予定の送信前にも、対象 Host に参加者が残っているかを確認します。</summary>
    /// <returns>このクラスタで最後の担当が退役した Host なら true です。</returns>
    internal bool RetiredHost(string hostId) => ledger.RetiredHost(hostId);

    /// <summary>プレビューだけでは退役記録も予約も作りません。</summary>
    /// <returns>現在の参加者からの確認結果です。</returns>
    public async Task<PeerRetirementPreview> PreviewAsync(PeerRetirementTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (await survey.ReadAsync(target, cancellationToken).ConfigureAwait(false)).Preview;
    }

    /// <summary>元の操作 ID で保存結果を読みます。代表が代わった後も退役記録自体は共有されています。</summary>
    /// <returns>応答が届かなかった場合も、再実行せずに確認した結果です。</returns>
    public async Task<PeerRetirementResult> ReadAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        ConfigurationOperation? operation = await journal.ReadAsync(Kind, operationId, cancellationToken).ConfigureAwait(false);
        PeerRetirementResult? saved = operation?.Result?.Deserialize<PeerRetirementResult>();
        if (saved is { Outcome: not EOutcome.Unknown })
        {
            return saved;
        }
        PeerRetirementLedger.Decision? record = await DecisionAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (record is not null)
        {
            DurableReceipt? receipt = await replication.GetOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (receipt is { Outcome: not EOutcome.Succeeded })
            {
                return new(operationId, record.Request.Target, EOutcome.Unknown, "retire.confirmationPending");
            }
            return new(operationId, record.Request.Target, EOutcome.Succeeded);
        }
        return saved ?? new(operationId, null, EOutcome.Unknown, "retire.unconfirmed");
    }

    /// <summary>確認に使った対象・参加者・担当が変わった場合は再確認を求めます。</summary>
    /// <returns>元の操作だけの結果です。これまでの予約や不明な結果は変更しません。</returns>
    public async Task<PeerRetirementResult> RetireAsync(PeerRetirementRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Guid id = request.OperationId;
        if (id == Guid.Empty || request.Target is null || string.IsNullOrWhiteSpace(request.Confirmation))
        {
            return new(id, request.Target, EOutcome.NotExecuted, "retire.invalid");
        }
        if (Interlocked.CompareExchange(ref accepting, 1, 0) != 0)
        {
            return new(id, request.Target, EOutcome.Unknown, "retire.busy");
        }
        try
        {
            using DerivedIdentityScope identities = new(EDerivedIdFormat.Uuid8);
            ConfigurationOperation? existing = await journal.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
            PeerRetirementLedger.Decision? committed = await DecisionAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing is not null || committed is not null)
            {
                if (existing is not null && !string.Equals(existing.Fingerprint, ContractJson.Hash(request), StringComparison.Ordinal)
                    || committed is not null && committed.Request != request)
                {
                    return new(id, request.Target, EOutcome.NotExecuted, "retire.mismatch");
                }
                return await ReadAsync(id, cancellationToken).ConfigureAwait(false);
            }
            if (await journal.IsRetiredAsync(Kind, id, cancellationToken).ConfigureAwait(false)
                || !await journal.BeginAsync(Kind, id, request, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return new(id, request.Target, EOutcome.Unknown, "retire.unconfirmed");
            }
            PeerRetirementResult result = await CommitAsync(request, cancellationToken).ConfigureAwait(false);
            await journal.CompleteAsync(Kind, id, result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            Volatile.Write(ref accepting, 0);
        }
    }

    /// <summary>確認済みの構成だけに新しい決定を追記します。旧機を含む過去の確認集合は縮めません。</summary>
    /// <returns>保存結果を確認できなければ、同じ操作 ID で照会を続けられます。</returns>
    private async Task<PeerRetirementResult> CommitAsync(PeerRetirementRequest request, CancellationToken cancellationToken = default)
    {
        PeerRetirementSurvey.Review review = await survey.ReadAsync(request.Target, cancellationToken).ConfigureAwait(false);
        if (review.Preview.Confirmation is null || !string.Equals(review.Preview.Confirmation, request.Confirmation, StringComparison.Ordinal))
        {
            return new(request.OperationId, request.Target, EOutcome.NotExecuted, review.Preview.Reason ?? "retire.changed");
        }
        PeerRetirementLedger.Decision decision = new(request, review.Preview.Coordinator!, review.Preview.Members.ToArray());
        DurableMutation change = new(ledger.Scope, request.OperationId.ToString("N"), null, NodeValue.FromObject(decision));
        DurableReceipt receipt = await replication.ReplicateGuardedAsync(request.OperationId, change, review.Members,
            token => survey.StillAbsentAsync(review, token), cancellationToken).ConfigureAwait(false);
        await ledger.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return new(request.OperationId, request.Target, receipt.Outcome, receipt.Reason);
    }

    /// <summary>結果の照会で別の操作を採用しないよう、元の操作 ID を照合します。</summary>
    /// <returns>このクラスタに共有された退役の決定です。</returns>
    private async Task<PeerRetirementLedger.Decision?> DecisionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DurableEntry? entry = await repository.ReadAsync(ledger.Scope, id.ToString("N"), cancellationToken).ConfigureAwait(false);
        PeerRetirementLedger.Decision? decision = entry?.Value?.Json.Deserialize<PeerRetirementLedger.Decision>(ContractJson.Options);
        if (decision is null || !ledger.Valid(decision) || decision.Request.OperationId != id)
        {
            return null;
        }
        return decision;
    }
}
