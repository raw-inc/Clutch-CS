using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>更新予約と完了フックを、同じ起動回の Peer から読み取ります。</summary>
internal sealed class ScheduledUpdateObservation(Func<string, CancellationToken, Task<HttpResponseMessage>> get)
{
    /// <summary>読み取りの応答だけが欠けたときは、元の待機期限内で同じ照会を続けます。</summary>
    /// <returns>指定した条件が成立したときの応答です。更新自体の成否は呼び出し元で確認します。</returns>
    internal async Task<T> WaitAsync<T>(string path, Func<T, bool> completed, TimeSpan? maximumWait = null, CancellationToken cancellationToken = default) where T : class
    {
        CancellationToken deadline = default;
        int missed = 0;
        string last = "未受信";
        T? result = null;

        async Task<bool> ObserveAsync(CancellationToken token = default)
        {
            deadline = token;
            token.ThrowIfCancellationRequested();
            using HttpResponseMessage response = await get(path, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.GatewayTimeout)
            {
                // 504 は応答の欠落だけでなく、解釈できない応答でも返ります。後者を待ち直すと障害を見落とします。
                Failure? failure = await ReadFailureAsync(response, path, token).ConfigureAwait(false);
                const string missing = "Observer.ResponseUnconfirmed";
                if (failure?.Outcome != EOutcome.Unknown || !string.Equals(failure?.Reason, missing, StringComparison.Ordinal))
                {
                    throw new HttpRequestException($"GET {path}: HTTP 504, outcome={failure?.Outcome}, reason={failure?.Reason}", null, response.StatusCode);
                }
                missed++;
                last = $"HTTP 504, reason={missing}";
                return false;
            }
            response.EnsureSuccessStatusCode();
            result = await response.Content.ReadFromJsonAsync<T>(ContractJson.Options, token).ConfigureAwait(false)
                ?? throw new InvalidDataException($"GET {path}: 応答に照会結果がありません。");
            last = $"HTTP {(int)response.StatusCode}、条件未成立";
            token.ThrowIfCancellationRequested();
            return completed(result);
        }

        OperationCanceledException expired;
        try
        {
            if (maximumWait is TimeSpan limit)
            {
                await CorePeer.WaitAsync(ObserveAsync, limit, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await CorePeer.WaitAsync(ObserveAsync, cancellationToken).ConfigureAwait(false);
            }
            return result!;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            expired = error;
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException($"GET {path}: 待機期限までに結果を確認できませんでした。最後の応答: {last}、応答未確認: {missed} 回", expired);
    }

    /// <summary>ClientHost が返した未確認の理由を、更新結果とは別に読み取ります。</summary>
    /// <returns>照会自体の結果と理由です。</returns>
    private static async Task<Failure?> ReadFailureAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken = default)
    {
        JsonException malformed;
        try
        {
            return await response.Content.ReadFromJsonAsync<Failure?>(ContractJson.Options, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException error)
        {
            malformed = error;
        }
        throw new HttpRequestException($"GET {path}: HTTP 504 の応答を読み取れません。", malformed, response.StatusCode);
    }

    /// <summary>管理 API のエラー応答です。</summary>
    private readonly record struct Failure(EOutcome Outcome, string? Reason, string? CommandId);
}
