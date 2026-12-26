using System.Text.Json;
using Microsoft.JSInterop;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Client.Services;

/// <summary>ブラウザーの保存領域とファイル書出しだけを委譲します。</summary>
internal sealed class BrowserStorage(IJSRuntime script)
{
    /// <summary>このWebUIで試験的な機能を常時有効にする設定を読みます。</summary>
    /// <returns>ブラウザーに保存された選択です。</returns>
    internal ValueTask<bool> ReadExperimentalPreferenceAsync(bool ignoreReadFailure = false, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeAsync<bool>(script, "contentsBrowser.readExperimentalPreferenceAsync", [ignoreReadFailure], cancellationToken);

    /// <summary>試験的な機能の選択をブラウザーへ保存します。</summary>
    /// <returns>保存の完了です。</returns>
    internal ValueTask SaveExperimentalPreferenceAsync(bool enabled, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeVoidAsync(script, "contentsBrowser.saveExperimentalPreferenceAsync", [enabled], cancellationToken);

    /// <summary>再読み込みでは草稿領域を再利用し、稼働中の別タブだけを分離します。</summary>
    /// <returns>ブラウザーがこの画面へ確保した草稿所有者です。</returns>
    internal ValueTask<Guid> ClaimDraftOwnerAsync(Guid? previous, Guid proposed, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeAsync<Guid>(script, "contentsEditorStore.owner", [previous, proposed], cancellationToken);

    /// <summary>移行対象のブラウザー保存値を内容変更せず読みます。</summary>
    /// <returns>保存された生の文字列です。</returns>
    public ValueTask<string?> ReadTextAsync(string key, bool session = false, CancellationToken cancellationToken = default)
    {
        return BrowserStorageInterop.InvokeAsync<string?>(script, "contentsBrowser.read", [key, session], cancellationToken);
    }

    /// <summary>端末に保持した型付き内容を取得します。</summary>
    /// <returns>保存値、または未保存です。</returns>
    public async ValueTask<T?> ReadAsync<T>(string key, bool session = false, CancellationToken cancellationToken = default)
    {
        string? text = await ReadTextAsync(key, session, cancellationToken).ConfigureAwait(false);
        return text is null ? default
                            : JsonSerializer.Deserialize<T>(text, ContractJson.Options);
    }

    /// <summary>副作用送信前に元の要求を端末へ保存します。</summary>
    /// <returns>ブラウザー保存の完了です。</returns>
    public ValueTask WriteAsync<T>(string key, T value, bool session = false, CancellationToken cancellationToken = default)
    {
        return WriteTextAsync(key, JsonSerializer.Serialize(value, ContractJson.Options), session, cancellationToken);
    }

    /// <summary>所有済みの同じJSONを再生成せず、保存先の現在値を確認して書き込みます。</summary>
    /// <returns>ブラウザー保存の完了です。</returns>
    internal ValueTask WriteTextAsync(string key, string text, bool session = false, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeVoidAsync(script, "contentsBrowser.write", [key, text, session], cancellationToken);

    /// <summary>読み込んだ後に別タブで更新されていない場合だけ IndexedDB に書き込みます。</summary>
    /// <returns>変更を保存できたかです。</returns>
    internal ValueTask<bool> ReplaceEditorDataAsync(string key, string? expected, string next, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeAsync<bool>(script, "contentsEditorStore.write", [key, next, expected], cancellationToken);

    /// <summary>移行前から変化していないデータだけを削除します。</summary>
    /// <returns>削除が確定したかです。</returns>
    internal ValueTask<bool> RemoveIfUnchangedAsync(string key, string expected, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeAsync<bool>(script, "contentsEditorStore.removeIfUnchanged", [key, expected], cancellationToken);

    /// <summary>表示言語をアクセシビリティ用の文書属性へ反映します。</summary>
    /// <returns>ブラウザー文書属性の更新です。</returns>
    public ValueTask SetLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        return BrowserStorageInterop.InvokeVoidAsync(script, "contentsBrowser.language", [language], cancellationToken);
    }

    /// <summary>正確なJSONをブラウザー downloadへ渡します。</summary>
    /// <returns>書出し要求の完了です。</returns>
    public ValueTask DownloadAsync<T>(string name, T value, CancellationToken cancellationToken = default)
    {
        return BrowserStorageInterop.InvokeVoidAsync(script, "contentsBrowser.download", [name, JsonSerializer.Serialize(value, ContractJson.Options)], cancellationToken);
    }

    /// <summary>指定したテキストをファイルとしてダウンロードします。</summary>
    /// <returns>ブラウザーへのダウンロード要求。</returns>
    internal ValueTask DownloadTextAsync(string name, string text, string contentType, CancellationToken cancellationToken = default)
        => BrowserStorageInterop.InvokeVoidAsync(script, "contentsBrowser.download", [name, text, contentType], cancellationToken);
}
