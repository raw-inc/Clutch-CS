using System.Runtime.Versioning;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.DeviceManagement;
using ReArtWord.Contents.BackgroundService.CoreService.DeviceManagement;
using ReArtWord.Contents.BackgroundService.Tests.Shared;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.DeviceManagement;

/// <summary>対話セッションとの通信で、必須の照会内容と省略可能な設定を区別します。</summary>
[SupportedOSPlatform("windows")]
public sealed class ConsoleSettingsWorkerTests
{
    /// <summary>必要な項目だけを含む要求を読み取り、応答も同じ形式で返せます。</summary>
    /// <returns>メモリ上でのフレームの読み書きです。</returns>
    [WindowsFact]
    public async Task ReadsMinimalRequestAndWritesReplyAsync()
    {
        using MemoryStream stream = new();
        await ConsoleSettingsWorker.WriteAsync(stream, new { read = new { area = "power" }, readInput = true }).ConfigureAwait(true);
        stream.Position = 0;
        ConsoleSettingsWorker.Request request = await ConsoleSettingsWorker.ReadAsync<ConsoleSettingsWorker.Request>(stream).ConfigureAwait(true);
        Assert.Equal(EDeviceArea.Power, request.Read.Area);
        Assert.True(request.ReadInput);
        Assert.Null(request.Change);
        Assert.Null(request.Before);

        stream.SetLength(0);
        await ConsoleSettingsWorker.WriteAsync(stream, new ConsoleSettingsWorker.Reply(Problem: "Device.InvalidRequest")).ConfigureAwait(true);
        stream.Position = 0;
        ConsoleSettingsWorker.Reply reply = await ConsoleSettingsWorker.ReadAsync<ConsoleSettingsWorker.Reply>(stream).ConfigureAwait(true);
        Assert.Equal("Device.InvalidRequest", reply.Problem);
        Assert.Null(reply.Activity);
    }

    /// <summary>要求全体が null の場合と、必須項目のない JSON をそれぞれ拒否します。</summary>
    /// <returns>不正なフレームの読み取り結果です。</returns>
    [WindowsFact]
    public async Task RejectsNullFrameAndMissingReadAsync()
    {
        using MemoryStream stream = new();
        await ConsoleSettingsWorker.WriteAsync<object?>(stream, null).ConfigureAwait(true);
        await ConsoleSettingsWorker.WriteAsync(stream, new { readInput = true }).ConfigureAwait(true);
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => ConsoleSettingsWorker.ReadAsync<ConsoleSettingsWorker.Request>(stream)).ConfigureAwait(true);
        await Assert.ThrowsAsync<JsonException>(() => ConsoleSettingsWorker.ReadAsync<ConsoleSettingsWorker.Request>(stream)).ConfigureAwait(true);
    }
}
