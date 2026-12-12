using ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Requests;

/// <summary>同じ ID と内容の要求が受付記録を読み終わるまで、結果照会に応答するための情報を保持します。</summary>
internal sealed class PendingReceiptReads
{
    private readonly Lock gate = new();
    private readonly Dictionary<(Guid Id, string Fingerprint), int> pending = [];

    /// <summary>同じ要求の並行した読取りを、一方が先に完了しても追跡できるように数えます。</summary>
    internal void Begin(Guid id, string fingerprint)
    {
        using (gate.EnterScope())
        {
            pending[(id, fingerprint)] = pending.GetValueOrDefault((id, fingerprint)) + 1;
        }
    }

    /// <summary>取り消しや読取り失敗も含め、最後の読取りが終わった時点で追跡を解除します。</summary>
    internal void End(Guid id, string fingerprint)
    {
        using (gate.EnterScope())
        {
            int remaining = pending[(id, fingerprint)] - 1;
            if (remaining == 0)
            {
                pending.Remove((id, fingerprint));
            }
            else
            {
                pending[(id, fingerprint)] = remaining;
            }
        }
    }

    /// <summary>同じ ID でも内容が異なる要求は別の照会として扱います。</summary>
    /// <returns>照会された要求の受付記録を確認中かどうかです。</returns>
    internal bool Contains(RequestQuery query)
    {
        using (gate.EnterScope())
        {
            return pending.ContainsKey((query.Id, query.Fingerprint));
        }
    }
}
