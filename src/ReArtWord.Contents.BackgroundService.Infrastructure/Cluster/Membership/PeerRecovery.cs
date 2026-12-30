using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;

/// <summary>明示初期化、永続復旧点と人の離脱を区別します。</summary>
internal sealed class PeerRecovery : IDisposable
{
    private readonly ClusterOptions options;
    private readonly IDurableRepository repository;
    private readonly PeerMembership membership;
    private readonly PeerKnownMembers known;
    private readonly SemaphoreSlim transitions = new(1, 1);
    private Func<CancellationToken, ValueTask<bool>>? readiness;
    private readonly Func<CancellationToken, Task>? discoverIdentity;
    private bool trustedRecovery;
    private bool initialCreationAuthorized;

    /// <summary>初回参加または再参加を完了し、単独復旧を許可したことを示す保存値です。</summary>
    private static string TrustedMarker => "trusted";

    /// <summary>全候補取得後の依存範囲隔離をCoreが確認する入口です。</summary>
    internal Func<CancellationToken, ValueTask<bool>>? ConflictReadinessCheck
    {
        get; set;
    }

    /// <summary>取込み直後の全候補から、依存する処理だけを制限できるか確認します。</summary>
    internal Func<IReadOnlyList<DurableEntry>, bool>? IsolateImportedConflicts
    {
        get; set;
    }

    /// <summary>参加中の Peer では、競合に依存しない待受を止めずに制限を反映します。</summary>
    internal void MarkSynchronizationConflict(IReadOnlyList<DurableEntry>? candidates)
    {
        // 一度でも Conflict にすると、次の生存確認までに無関係な待受も停止します。
        // 対象を特定できなかった場合や検査中の例外では、従来どおり全体を保留します。
        bool isolated = false;
        try
        {
            isolated = candidates is not null && 0 < candidates.Count && IsolateImportedConflicts is { } isolate
                && membership.Snapshot().Any(peer => peer.InstanceId == membership.InstanceId && PeerStatusRules.CanParticipate(peer.Status))
                && isolate(candidates);
        }
        finally
        {
            membership.SetContentConflict(isolated);
        }
    }

    /// <summary>参加状態と永続マーカーを接続します。</summary>
    public PeerRecovery(ClusterOptions options, IDurableRepository repository, PeerMembership membership, Func<CancellationToken, Task>? discoverIdentity = null)
    {
        this.options = options;
        this.repository = repository;
        this.membership = membership;
        this.discoverIdentity = discoverIdentity;
        known = new PeerKnownMembers(options, repository, membership);
    }

    /// <summary>実必要条件の確認処理です。</summary>
    public Func<CancellationToken, ValueTask<bool>>? ReadinessCheck
    {
        get => CheckAdmissionAsync;
        set => readiness = value;
    }

    /// <summary>人が明示離脱させたか。</summary>
    public bool Detached
    {
        get; private set;
    }

    /// <summary>明示初期化と検証済み復旧点以外は同期を待ちます。</summary>
    /// <returns>初期状態の確定。</returns>
    public Task InitializeAsync(CancellationToken cancellationToken = default) => TransitionAsync(InitializeCoreAsync, cancellationToken);

    /// <summary>初期の意図と復旧マーカーを同じ排他内で読みます。</summary>
    /// <returns>初期状態の確定です。</returns>
    private async Task InitializeCoreAsync(CancellationToken cancellationToken = default)
    {
        DurableEntry? marker = await repository.ReadAsync("cluster:" + options.Id, options.PeerId, cancellationToken).ConfigureAwait(false);
        await known.InitializeAsync(marker is not null, cancellationToken).ConfigureAwait(false);
        Detached = marker?.Value?.GetString() is "detached";

        // 復旧の参加条件は現在値と未確定予約です。過去本文の検証は、その本文を使用する照会・同期へ限定します。
        _ = await repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false);
        membership.SetLocal(EPeerStatus.Syncing);
        if (Detached)
        {
            membership.SetLocal(EPeerStatus.Detached);
            return;
        }
        trustedRecovery = string.Equals(marker?.Value?.GetString(), TrustedMarker, StringComparison.Ordinal);
        initialCreationAuthorized = options.NewCluster && marker is null;
        if (initialCreationAuthorized)
        {
            if (discoverIdentity is not null)
            {
                await discoverIdentity(cancellationToken).ConfigureAwait(false);
            }
            await BecomeReadyCoreAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>発見猶予後、全停止からの信頼可能な一台復旧だけを許します。</summary>
    /// <returns>復旧確認。</returns>
    public Task RecoverAloneAsync(CancellationToken cancellationToken = default) => TransitionAsync(RecoverAloneCoreAsync, cancellationToken);

    /// <summary>ローカルの参加意図を変更させずに単独復旧を検証します。</summary>
    /// <returns>復旧確認です。</returns>
    private async Task RecoverAloneCoreAsync(CancellationToken cancellationToken = default)
    {
        EPeerStatus local = membership.Snapshot().Single(peer => string.Equals(peer.PeerId, options.PeerId, StringComparison.Ordinal)).Status;
        if ((trustedRecovery || initialCreationAuthorized) && !Detached && local is EPeerStatus.Syncing or EPeerStatus.Unavailable && !membership.Snapshot().Any(peer => !string.Equals(peer.PeerId, options.PeerId, StringComparison.Ordinal) && PeerStatusRules.CanParticipate(peer.Status)))
        {
            if (!await CheckAdmissionAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            _ = await repository.GetSharedVersionAsync(cancellationToken).ConfigureAwait(false);
            await BecomeReadyCoreAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>ローカルの参加条件が回復したら、明示離脱中は離脱に、それ以外は同期待ちに戻します。</summary>
    /// <returns>実際の必要条件を確認したローカル状態更新です。</returns>
    public ValueTask CheckAvailabilityAsync(CancellationToken cancellationToken = default) => new(TransitionAsync(CheckAvailabilityCoreAsync, cancellationToken));

    /// <summary>必要条件の待機を挟んでもローカル遷移を交差させません。</summary>
    /// <returns>現在の意図に対応する状態確認です。</returns>
    private async Task CheckAvailabilityCoreAsync(CancellationToken cancellationToken = default)
    {
        long revision = membership.LocalStatusRevision;
        if (!await CheckReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            membership.SetLocal(EPeerStatus.Unavailable);
        }
        else if (known.IsCurrent)
        {
            if (Detached)
            {
                membership.TrySetLocal(EPeerStatus.Detached, revision);
            }
            else
            {
                EPeerStatus status = membership.Snapshot().Single(peer => peer.InstanceId == membership.InstanceId).Status;
                int conflicts = (await repository.GetConflictsAsync(string.Empty, cancellationToken).ConfigureAwait(false)).Count;
                if (status == EPeerStatus.Unavailable)
                {
                    // Unavailable のままでは、相手は保存の確定・中止をこの Peer に照会できません。
                    // 未決の準備が解消するまで同期も完了しないため、通常参加とは分けて照会を再開します。
                    membership.TrySetLocal(conflicts == 0 ? EPeerStatus.Syncing
                                                          : EPeerStatus.Conflict, revision);
                    return;
                }
                if (status == EPeerStatus.Conflict && conflicts == 0 && !membership.IdentityConflict)
                {
                    // 内容の解消だけではReadyへ進めず、相手との同期確認を再開します。
                    membership.TrySetLocal(EPeerStatus.Syncing, revision);
                }
                if ((status == EPeerStatus.Degraded && conflicts == 0) || (status == EPeerStatus.Conflict && conflicts != 0 && !membership.IdentityConflict && ConflictReadinessCheck is not null))
                {
                    await BecomeReadyCoreAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>明示離脱を保存します。</summary>
    /// <returns>離脱の完了。</returns>
    public Task DetachAsync(CancellationToken cancellationToken = default) => TransitionAsync(DetachCoreAsync, cancellationToken);

    /// <summary>明示離脱とその永続マーカーを一つの遷移で保存します。</summary>
    /// <returns>離脱保存の完了です。</returns>
    private async Task DetachCoreAsync(CancellationToken cancellationToken = default)
    {
        Detached = true;
        membership.SetLocal(EPeerStatus.Detached);
        await SaveMarkerAsync("detached", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>再参加は実同期を経由します。</summary>
    /// <returns>再参加開始。</returns>
    public Task RejoinAsync(CancellationToken cancellationToken = default) => TransitionAsync(RejoinCoreAsync, cancellationToken);

    /// <summary>同期の再開とマーカーを一つの遷移にします。</summary>
    /// <returns>再参加開始の保存です。</returns>
    private async Task RejoinCoreAsync(CancellationToken cancellationToken = default)
    {
        Detached = false;
        trustedRecovery = false;
        initialCreationAuthorized = false;
        membership.SetLocal(EPeerStatus.Syncing);
        await SaveMarkerAsync("rejoining", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>実必要条件を満たした復旧点だけを保存します。</summary>
    /// <returns>状態確認の完了。</returns>
    public Task BecomeReadyAsync(CancellationToken cancellationToken = default) => TransitionAsync(BecomeReadyCoreAsync, cancellationToken);

    /// <summary>確認待ちに離脱マーカーを書き換えず、通常参加を保存します。</summary>
    /// <returns>準備と保存の完了です。</returns>
    private async Task BecomeReadyCoreAsync(CancellationToken cancellationToken = default)
    {
        long revision = membership.LocalStatusRevision;
        bool contentConflict = (await repository.GetConflictsAsync(string.Empty, cancellationToken).ConfigureAwait(false)).Count != 0;
        bool isolated = !contentConflict || (ConflictReadinessCheck is not null && await ConflictReadinessCheck(cancellationToken).ConfigureAwait(false));
        if (!membership.IdentityConflict && isolated && !Detached && ReadinessCheck is not null && await ReadinessCheck(cancellationToken).ConfigureAwait(false))
        {
            await AdmitAsync(contentConflict ? EPeerStatus.Degraded
                                             : EPeerStatus.Ready, revision, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>通常参加できた実体だけに、次回の単独復旧を許可します。</summary>
    /// <returns>参加判定と復旧記録の反映です。</returns>
    private async Task AdmitAsync(EPeerStatus status, long revision, CancellationToken cancellationToken = default)
    {
        // 準備の確認中も生存通知は届きます。保存先の読み取りを待つ間に判明した競合もここで確認します。
        DurableEntry? current = await repository.ReadAsync("cluster:" + options.Id, options.PeerId, cancellationToken).ConfigureAwait(false);
        if (membership.IdentityConflict || !known.IsCurrent)
        {
            return;
        }

        DurableEntry? written = null;
        if (!string.Equals(current?.Value?.GetString(), TrustedMarker, StringComparison.Ordinal))
        {
            written = await WriteMarkerAsync(TrustedMarker, current?.Version, cancellationToken).ConfigureAwait(false);
            if (!known.IsCurrent)
            {
                _ = await RevokeAdmissionAsync(written, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        if (membership.TrySetLocal(status, revision))
        {
            trustedRecovery = true;
            initialCreationAuthorized = false;
        }
        else if (written is not null)
        {
            _ = await RevokeAdmissionAsync(written, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>参加できなかった場合は、次の起動時に単独復旧しないよう今回書いた版だけを戻します。</summary>
    /// <returns>同期待ちに戻した参加記録です。</returns>
    private Task<DurableEntry> RevokeAdmissionAsync(DurableEntry written, CancellationToken cancellationToken = default)
        => WriteMarkerAsync("rejoining", written.Version, cancellationToken);

    /// <summary>人の離脱と検証済み復旧点を保存します。</summary>
    /// <returns>保存完了。</returns>
    private async Task SaveMarkerAsync(string value, CancellationToken cancellationToken = default)
    {
        string scope = "cluster:" + options.Id;
        DurableEntry? current = await repository.ReadAsync(scope, options.PeerId, cancellationToken).ConfigureAwait(false);
        if (string.Equals(current?.Value?.GetString(), value, StringComparison.Ordinal))
        {
            return;
        }
        _ = await WriteMarkerAsync(value, current?.Version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>読み取った版が変わっていない場合だけ、参加状態を更新します。</summary>
    /// <returns>今回保存した参加記録です。</returns>
    private async Task<DurableEntry> WriteMarkerAsync(string value, string? expectedVersion, CancellationToken cancellationToken = default)
    {
        DurableMutation mutation = new("cluster:" + options.Id, options.PeerId, expectedVersion, NodeValue.FromObject(value));
        DurableReceipt receipt = await repository.ApplyBatchAsync(OperationIdentity.Create(shared: false), [mutation], cancellationToken).ConfigureAwait(false);
        if (receipt.Outcome != EOutcome.Succeeded)
        {
            throw new InvalidDataException("参加状態を保存できません。");
        }
        return receipt.Entries.Single();
    }

    /// <summary>参加を確定する前に、参加条件の確認中に届いた通知まで保存できていることを確かめます。</summary>
    /// <returns>未保存の変更がなく、通常参加の条件を満たしたかどうかです。</returns>
    private async ValueTask<bool> CheckAdmissionAsync(CancellationToken cancellationToken = default)
        => await CheckReadyAsync(cancellationToken).ConfigureAwait(false) && known.IsCurrent;

    /// <summary>既に稼働している Peer は、次の保存を待つ通知があるだけでは参加不能にしません。</summary>
    /// <returns>書き込みとローカルの参加条件に問題がないかどうかです。</returns>
    private async ValueTask<bool> CheckReadyAsync(CancellationToken cancellationToken = default)
        => await known.SaveChangesAsync(cancellationToken).ConfigureAwait(false)
            && readiness is not null && await readiness(cancellationToken).ConfigureAwait(false);

    /// <summary>受理した参加事実の変化を保持してから通常処理へ進めます。</summary>
    /// <returns>現在の既知集合が保存済みか。</returns>
    public ValueTask<bool> PersistKnownAsync(CancellationToken cancellationToken = default) => known.FlushAsync(cancellationToken);

    /// <summary>ローカル既知集合の同期資源を解放します。</summary>
    public void Dispose()
    {
        known.Dispose();
        transitions.Dispose();
    }

    /// <summary>ローカル遷移を直列化し、内部呼出しでは再取得しません。</summary>
    /// <returns>永続マーカーを含む一つの遷移の完了です。</returns>
    private async Task TransitionAsync(Func<CancellationToken, Task> transition, CancellationToken cancellationToken = default)
    {
        await transitions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await transition(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            transitions.Release();
        }
    }
}
