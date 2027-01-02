using System.Net;
using System.Net.Sockets;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>試験用 HTTP サーバーの応答ヘッダーを設定している間だけ、待受の終了を待たせます。</summary>
internal sealed class LoopbackHttpListener : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly Lock gate = new();
    private bool closing;

    /// <summary>試験ごとに割り当てたループバック URL で待受を開始します。</summary>
    internal LoopbackHttpListener()
    {
        using TcpListener reservation = new(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        BaseUri = new Uri("http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/");
        listener.Prefixes.Add(BaseUri.AbsoluteUri);
        listener.Start();
    }

    /// <summary>試験クライアントが接続するアドレスです。</summary>
    internal Uri BaseUri
    {
        get;
    }

    /// <summary>次の要求を待ちます。待機中の受信はリスナーを閉じて中断します。</summary>
    /// <returns>受信した要求と応答先です。</returns>
    internal Task<HttpListenerContext> GetContextAsync() => listener.GetContextAsync();

    /// <summary>待受の終了が始まっていなければ、応答の長さとヘッダーをまとめて設定します。</summary>
    /// <returns>本文を送信できる場合は true です。</returns>
    internal bool TryPrepare(HttpListenerResponse response, int status, string contentType, long length, IReadOnlyDictionary<string, string>? headers = null)
    {
        lock (gate)
        {
            if (closing)
            {
                return false;
            }
            response.StatusCode = status;
            response.ContentType = contentType;
            response.ContentLength64 = length;
            if (headers is not null)
            {
                foreach ((string name, string value) in headers)
                {
                    response.Headers[name] = value;
                }
            }
            return true;
        }
    }

    /// <summary>新たな応答を止め、受信待ちや送信中の接続を閉じます。</summary>
    public void Dispose()
    {
        // Linux では HttpListener.Close() で処理中の接続も閉じ、未送信のヘッダーまで確定します。
        // 取消を通知しただけでは、応答の準備を再開した側がその後で ContentLength64 を変更し得ます。
        // ヘッダーの設定と停止の開始を排他し、通信や応答を保留する試験の処理はロックの外に置きます。
        // https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.HttpListener/src/System/Net/Managed/HttpListener.Managed.cs
        // https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.HttpListener/src/System/Net/Managed/HttpResponseStream.Managed.cs
        lock (gate)
        {
            if (closing)
            {
                return;
            }
            closing = true;
        }
        listener.Close();
    }
}
