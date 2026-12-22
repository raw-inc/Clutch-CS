using System.Text.Json;
using Microsoft.AspNetCore.Components;
using ReArtWord.Contents.BackgroundService.Client.Services;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster;
using ReArtWord.Contents.BackgroundService.Contracts.Cluster.Retirement;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;

namespace ReArtWord.Contents.BackgroundService.Client.Pages.Overview;

/// <summary>退役時の確認対象を固定し、通信が切れたときは同じ操作の照会だけを案内します。</summary>
// 抑制理由: Razor が生成する公開宣言に合わせます。
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515", Justification = "Razor が生成する公開宣言と同じ型を構成するため。")]
public sealed partial class PeerRetirementPanel
{
    [Inject]
    private ManagementApi Api
    {
        get; set;
    } = null!;

    [Inject]
    private ConnectionState Connection
    {
        get; set;
    } = null!;

    private string? selected;
    private string? typed;
    private string? notice;
    private string? operation;
    private bool busy;
    private PeerRetirementPreview? preview;
    private PeerRetirementResult? result;

    private string? Owner => Connection.Current?.Coordinator;
    private PeerInfo[] Available => Connection.Current?.Peers.Where(peer => peer.Status == EPeerStatus.Unavailable
        && peer.InstanceId != Connection.Current.InstanceId).OrderBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray() ?? [];

    private PeerRetirementTarget? Target
    {
        get
        {
            if (!Connection.Connected || Api.SelectedClusterId is not { } cluster || !Guid.TryParse(selected, out Guid id)
                || Available.FirstOrDefault(peer => peer.InstanceId == id) is not { } target)
            {
                return null;
            }
            return new(cluster, target.PeerId, target.HostId, target.InstanceId);
        }
    }

    private bool CanRetire => !busy && preview?.Confirmation is not null && preview.Target == Target
        && string.Equals(preview.Coordinator, Owner, StringComparison.Ordinal)
        && string.Equals(preview.Target.PeerId, typed, StringComparison.Ordinal);

    /// <summary>対象を選び直すと、以前の確認内容は使えません。</summary>
    private void Choose(ChangeEventArgs change)
    {
        selected = change.Value?.ToString();
        typed = null;
        preview = null;
        notice = null;
    }

    /// <summary>接続中の Peer を切り替えず、同じクラスタの Coordinator で影響を調べます。</summary>
    /// <returns>現在も同じ対象を表示している場合にだけ結果を反映します。</returns>
    private async Task PreviewAsync(CancellationToken cancellationToken = default)
    {
        if (Target is not { } target || Owner is not { } coordinator || busy)
        {
            return;
        }
        busy = true;
        notice = null;
        preview = null;
        typed = null;
        try
        {
            PeerRetirementPreview? checkedTarget = await Api.PostForPeerAsync<PeerRetirementPreview>("/api/cluster/retire/preview", target, coordinator, target.ClusterId, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (target == Target && checkedTarget?.Target == target && string.Equals(Owner, coordinator, StringComparison.Ordinal))
            {
                preview = checkedTarget;
            }
            else
            {
                notice = "retire.changed";
            }
        }
        catch (Exception error) when (Expected(error))
        {
            notice = "retire.unconfirmed";
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>確認値を一度だけ使い、応答を受け取れなかった場合も操作 ID を残します。</summary>
    /// <returns>退役要求への応答と参加状態の更新です。</returns>
    private async Task SubmitAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetire || preview is not { Confirmation: { } token } plan)
        {
            return;
        }
        PeerRetirementRequest request = new(Guid.NewGuid(), plan.Target, token);
        operation = request.OperationId.ToString();
        busy = true;
        notice = null;
        result = null;
        preview = null;
        typed = null;
        try
        {
            result = await Api.PostForPeerAsync<PeerRetirementResult>("/api/v2/cluster/retire", request, plan.Coordinator, plan.Target.ClusterId, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (result?.Outcome == EOutcome.Succeeded)
            {
                await Connection.RefreshAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
            }
            else if (result is null)
            {
                notice = "retire.checkResult";
            }
        }
        catch (Exception error) when (Expected(error))
        {
            notice = "retire.checkResult";
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>担当が代わった場合も、現在接続中のクラスタ以外へ照会しません。</summary>
    /// <returns>元の操作の結果です。</returns>
    private async Task QueryAsync(CancellationToken cancellationToken = default)
    {
        if (busy || !Guid.TryParse(operation, out Guid id) || Api.SelectedClusterId is not { } cluster)
        {
            return;
        }
        busy = true;
        result = null;
        notice = null;
        try
        {
            result = await Api.GetForPeerAsync<PeerRetirementResult>("/api/cluster/retire/operations/" + id, Owner ?? Api.SelectedPeerId, cluster, cancellationToken).ConfigureAwait(true);
            if (result is null)
            {
                notice = "retire.checkResult";
            }
        }
        catch (Exception error) when (Expected(error))
        {
            notice = "retire.checkResult";
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>確認不能な結果を、退役や拒否の確定として表示しません。</summary>
    /// <returns>接続や応答の取得に失敗した場合は true です。</returns>
    private static bool Expected(Exception error) => error is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException;
}
