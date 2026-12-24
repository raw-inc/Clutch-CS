namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Observers;

/// <summary>管理コマンドの接続先を、明示されたローカルの ClientHost だけに制限します。</summary>
public static class ManagementAddress
{
    /// <summary>別の接続先への転送やパスの差し替えを許可しません。</summary>
    /// <returns>ループバックの HTTP または HTTPS のルート URL です。</returns>
    public static Uri Parse(string address)
    {
        Uri uri = new(address, UriKind.Absolute);
        string root = "/";
        if (!uri.IsLoopback || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !string.Equals(uri.AbsolutePath, root, StringComparison.Ordinal))
        {
            throw new ArgumentException("Specify the loopback URL of a running ClientHost.", nameof(address));
        }
        return uri;
    }
}
