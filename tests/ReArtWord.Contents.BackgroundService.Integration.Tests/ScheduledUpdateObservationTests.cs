using System.Net;
using System.Net.Http.Json;
using System.Text;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Integration.Tests;

/// <summary>更新の成否と、ClientHost が照会の応答を受け取れなかった場合を区別します。</summary>
public sealed class ScheduledUpdateObservationTests
{
    /// <summary>途中で応答が欠けても対象や期限を変えず、失敗を含む確定結果を呼び出し元へ返します。</summary>
    /// <returns>確認できた操作の成否と照会回数です。</returns>
    [Theory]
    [InlineData(EOutcome.Succeeded)]
    [InlineData(EOutcome.Failed)]
    public async Task MissingReplyDoesNotReplaceTheFinalOutcomeAsync(EOutcome outcome)
    {
        const string path = "api/updates/schedules/one";
        List<CancellationToken> calls = [];
        ScheduledUpdateObservation observer = new((read, token) =>
        {
            Assert.Equal(path, read);
            calls.Add(token);
            HttpResponseMessage reply = calls.Count switch
            {
                1 => Missed(),
                2 => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Progress(false, EOutcome.Unknown), options: ContractJson.Options) },
                3 => Missed(),
                _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Progress(true, outcome), options: ContractJson.Options) },
            };
            return Task.FromResult(reply);
        });

        Progress final = await observer.WaitAsync<Progress>(path, value => value.Completed).ConfigureAwait(true);
        Assert.Equal(outcome, final.Outcome);
        Assert.Equal(4, calls.Count);
        Assert.All(calls, token => Assert.Equal(calls[0], token));
    }

    /// <summary>504 でも応答の欠落と断定できない場合は、同じ照会を繰り返しません。</summary>
    /// <returns>初回の異常をそのまま検出できることの確認です。</returns>
    [Theory]
    [InlineData(HttpStatusCode.GatewayTimeout, "not JSON")]
    [InlineData(HttpStatusCode.GatewayTimeout, "null")]
    [InlineData(HttpStatusCode.GatewayTimeout, """{"outcome":"unknown","reason":"Observer.ResponseMalformed","commandId":""}""")]
    [InlineData(HttpStatusCode.GatewayTimeout, """{"outcome":"failed","reason":"Observer.ResponseUnconfirmed","commandId":""}""")]
    [InlineData(HttpStatusCode.Conflict, """{"outcome":"unknown","reason":"Observer.ResponseUnconfirmed","commandId":""}""")]
    [InlineData(HttpStatusCode.NotFound, "")]
    public async Task OtherErrorsAreNotRetriedAsync(HttpStatusCode status, string body)
    {
        int calls = 0;
        ScheduledUpdateObservation observer = new((_, _) =>
        {
            Assert.Equal(1, ++calls);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        });

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => observer.WaitAsync<Progress>("api/executions", _ => true));
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(1, calls);
    }

    /// <summary>照会の欠落が続いても、呼び出し元の期限で失敗し、最後の理由を残します。</summary>
    /// <returns>元の照会先と未確認の理由です。</returns>
    [Fact]
    public async Task MissingRepliesCannotExtendTheOriginalDeadlineAsync()
    {
        const string path = "api/executions";
        ScheduledUpdateObservation observer = new((_, _) => Task.FromResult(Missed()));

        // 待機期限そのものを短く設定し、処理速度や特定の照会回数には依存させません。
        TimeoutException failure = await Assert.ThrowsAsync<TimeoutException>(() => observer.WaitAsync<Progress>(path, _ => true, TimeSpan.FromSeconds(1)));
        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("Observer.ResponseUnconfirmed", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>送信中に呼び出し元が取り消した場合は、待機期限の超過に置き換えません。</summary>
    /// <returns>取り消し元と追加の送信がないことの確認です。</returns>
    [Fact]
    public async Task CancellationIsNotAReadTimeoutAsync()
    {
        using CancellationTokenSource caller = new();
        int calls = 0;
        ScheduledUpdateObservation observer = new(async (_, token) =>
        {
            calls++;
            await caller.CancelAsync().ConfigureAwait(true);
            return await Task.FromCanceled<HttpResponseMessage>(token).ConfigureAwait(true);
        });

        OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            observer.WaitAsync<Progress>("api/executions", _ => true, cancellationToken: caller.Token));
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.Equal(1, calls);
    }

    /// <summary>読み取り専用の管理要求について、応答を確認できなかった場合を再現します。</summary>
    /// <returns>ClientHost と同じ形式のエラーです。</returns>
    private static HttpResponseMessage Missed()
        => new(HttpStatusCode.GatewayTimeout)
        {
            Content = JsonContent.Create(new { Outcome = EOutcome.Unknown, Reason = "Observer.ResponseUnconfirmed", commandId = "" }, options: ContractJson.Options),
        };

    /// <summary>確認できるまでの状態と、確認後の成否を表す試験用の応答です。</summary>
    private sealed record Progress(bool Completed, EOutcome Outcome);
}
