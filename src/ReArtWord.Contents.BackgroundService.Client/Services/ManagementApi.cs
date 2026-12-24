using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReArtWord.Contents.BackgroundService.Client.Localization;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Management;

namespace ReArtWord.Contents.BackgroundService.Client.Services;

/// <summary>型付き管理要求を一度だけ送信します。</summary>
internal sealed class ManagementApi
{
    private readonly HttpClient client;
    private readonly ServerClock serverClock;
    private readonly Lock reading = new();
    private readonly JsonSerializerOptions observationOptions;
    private long responseStarted;

    /// <summary>最終受信からの経過時間の復元に使う時計と、再利用するJSON設定を接続します。</summary>
    public ManagementApi(HttpClient client, ServerClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        this.client = client;
        serverClock = clock ?? new();
        observationOptions = new(responseOptions);
        observationOptions.Converters.Add(new PeerObservationJsonConverter(age => serverClock.ObserveAge(age, responseStarted)));
    }

    /// <summary>観測元と同じ時刻軸で鮮度を判断します。</summary>
    internal DateTimeOffset UtcNow => serverClock.UtcNow;

    /// <summary>ブラウザー内の更新間隔を、日時補正に影響されず測ります。</summary>
    internal long Timestamp => serverClock.Timestamp;

    /// <summary>同じブラウザー内で開始した計測の経過時間を返します。</summary>
    /// <returns>ポーリング間隔の判定に使う経過時間です。</returns>
    internal TimeSpan ElapsedSince(long started) => serverClock.ElapsedSince(started);
    private static readonly JsonSerializerOptions responseOptions = new(ContractJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    /// <summary>手動ノード要求を初回送信前に作成し、準備中の待ち時間も5分の受付期間から差し引きます。</summary>
    /// <returns>ClientHostの時計へ固定した期限と元の要求です。同じ操作を再送するときは、この戻り値をそのまま使用します。</returns>
    internal async Task<ClockedNodeCommand> PrepareNodeCommandAsync(Func<DateTimeOffset, RemoteExecutionRequest> create, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        long started = serverClock.Timestamp;
        ClientRequestClockSnapshot sample = await GetAsync<ClientRequestClockSnapshot>("/api/request-clock", cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The operation admission clock could not be confirmed.");
        TimeSpan remaining = TimeSpan.FromMinutes(5) - serverClock.ElapsedSince(started);
        if (sample.InstanceId == Guid.Empty || sample.ElapsedTicks < 0 || remaining <= TimeSpan.Zero)
        {
            throw new InvalidDataException("The operation admission clock could not be confirmed.");
        }

        // 応答の日時は本文の表記にだけ使います。期限はClientHostの経過時間に固定するため、
        // ブラウザーやClientHostのUTCが補正されても、POST時に「今から5分」へ作り直しません。
        RemoteExecutionRequest request = create(sample.ObservedAt + remaining);
        RequestClockStamp stamp = new(sample.InstanceId, checked(sample.ElapsedTicks + remaining.Ticks), sample.ObservedAt);
        return new(request, stamp);
    }

    /// <summary>キャッシュ内の応答もHTTP応答と同じ部分DTOの読み取り規則を使用します。</summary>
    /// <returns>既知の項目を読み取った応答です。</returns>
    internal static T? ReadResponse<T>(JsonElement value) => value.Deserialize<T>(responseOptions);

    /// <summary>利用者が指定した記録用表示名です。認証には使用しません。</summary>
    public string? DisplayName
    {
        get; set;
    }

    /// <summary>明示選択した発見済みPeerです。nullは未選択です。</summary>
    public string? SelectedPeerId
    {
        get; set;
    }

    /// <summary>Observerで発見して明示選択したクラスタです。</summary>
    public string? SelectedClusterId
    {
        get; set;
    }

    /// <summary>管理APIから実行結果を照会します。</summary>
    /// <returns>取得できた型付き結果です。</returns>
    public Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        return SendAsync<T>(HttpMethod.Get, path, null, SelectedClusterId, SelectedPeerId, null, cancellationToken);
    }

    /// <summary>固定した要求を管理APIへ一度送信します。</summary>
    /// <returns>受付または実処理の結果です。</returns>
    public Task<T?> PostAsync<T>(string path, object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<T>(HttpMethod.Post, path, request, SelectedClusterId, SelectedPeerId, null, cancellationToken);
    }

    /// <summary>明示した更新要求を管理APIへ送ります。</summary>
    /// <returns>HTTPで確認した結果です。</returns>
    public Task<T?> PutAsync<T>(string path, object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<T>(HttpMethod.Put, path, request, SelectedClusterId, SelectedPeerId, null, cancellationToken);
    }

    /// <summary>画面を開いた時点のクラスタへ秘密等の更新を送ります。</summary>
    /// <returns>固定した対象の管理結果です。</returns>
    public Task<T?> PutForPeerAsync<T>(string path, object request, string? peerId, string? clusterId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<T>(HttpMethod.Put, path, request, clusterId, peerId, null, cancellationToken);
    }

    /// <summary>操作開始時に固定したPeerへ照会します。</summary>
    /// <returns>指定Peerの結果です。</returns>
    public Task<T?> GetForPeerAsync<T>(string path, string? peerId, string? clusterId = null, CancellationToken cancellationToken = default)
    {
        return SendAsync<T>(HttpMethod.Get, path, null, clusterId, peerId, null, cancellationToken);
    }

    /// <summary>元要求のPeerへ明示した回復処理を送信します。</summary>
    /// <returns>指定Peerの回復結果です。</returns>
    public Task<T?> PostForPeerAsync<T>(string path, object request, string? peerId, string? clusterId = null, Guid? requestId = null, CancellationToken cancellationToken = default)
    {
        return SendAsync<T>(HttpMethod.Post, path, request, clusterId, peerId, requestId, cancellationToken);
    }

    /// <summary>状態コードを確認し秘密を含む例外本文は画面に出しません。</summary>
    /// <returns>型付きの応答です。</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, string? clusterId, string? peerId, Guid? fixedRequestId, CancellationToken cancellationToken = default)
    {
        if (method == HttpMethod.Get && (clusterId is not null || peerId is not null))
        {
            string separator = "?";
            if (path.Contains('?', StringComparison.Ordinal))
            {
                separator = "&";
            }
            path += separator + "_cluster=" + Uri.EscapeDataString(clusterId ?? string.Empty) + "&_peer=" + Uri.EscapeDataString(peerId ?? string.Empty);
        }
        using HttpRequestMessage request = new(method, path);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
        if (OperatingSystem.IsBrowser())
        {
            Microsoft.AspNetCore.Components.WebAssembly.Http.WebAssemblyHttpRequestMessageExtensions.SetBrowserRequestCache(request,
                Microsoft.AspNetCore.Components.WebAssembly.Http.BrowserRequestCache.NoStore);
        }
        if (!string.IsNullOrWhiteSpace(DisplayName))
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(DisplayName.Length, 120);
            request.Headers.Add("X-Contents-Display-Name", DisplayName);
        }
        SetTargetHeaders(request, clusterId, peerId);
        if (body is not null)
        {
            JsonElement value = JsonSerializer.SerializeToElement(body, ContractJson.Options);
            string operationKey = "operationId";
            Guid requestId = fixedRequestId ?? Guid.NewGuid();
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(operationKey, out JsonElement operation))
            {
                Guid domainId = operation.GetGuid();
                if (fixedRequestId is not null && fixedRequestId != domainId)
                {
                    throw UiError.InvalidOperation("The original operation ID does not match the request body.");
                }
                requestId = domainId;
            }
            request.Headers.Add("X-Contents-Request", requestId.ToString("D"));
            request.Content = JsonContent.Create(body, options: ContractJson.Options);
        }
        long started = serverClock.Timestamp;
        Guid observation = Guid.NewGuid();
        long observationOrder = serverClock.NextRequestOrder();
        request.Headers.Add(ObservationHeaders.Request, observation.ToString("D"));
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? observedAt = serverClock.Observe(response.Headers, started, observation, observationOrder);
        if (!response.IsSuccessStatusCode)
        {
            string template = "The management API could not confirm the operation ({0}). Query side-effect requests using the same operation ID.";
            string reason = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, (int)response.StatusCode);
            throw UiError.Attach(new HttpRequestException(reason, null, response.StatusCode), template, (int)response.StatusCode);
        }
        string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        T? result;

        // JSONの復元は同期処理です。この間だけ要求開始位置を固定することで、型情報のキャッシュを
        // 再利用しつつ、同時に届いた別応答の通信時間を混ぜないようにします。
        using (reading.EnterScope())
        {
            responseStarted = started;
            result = JsonSerializer.Deserialize<T>(content, observationOptions);
        }
        bool mismatched = observedAt is null && (response.Headers.Contains(ObservationHeaders.Request) || response.Headers.Contains(ObservationHeaders.Sequence));
        return ObservationResponses.Receive(result, age => serverClock.ObserveAge(age, started), observedAt, mismatched);
    }

    /// <summary>指定されたクラスタとピアを要求ヘッダーに設定します。</summary>
    private static void SetTargetHeaders(HttpRequestMessage request, string? clusterId, string? peerId)
    {
        if (clusterId is not null)
        {
            request.Headers.Add("X-Contents-Cluster", clusterId);
        }
        if (peerId is not null)
        {
            request.Headers.Add("X-Contents-Peer", peerId);
        }
    }
}
