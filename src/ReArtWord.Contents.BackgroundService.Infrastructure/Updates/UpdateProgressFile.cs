using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Updates;

/// <summary>更新進捗の確定保存で、一時的なWindowsのファイル置換競合を吸収します。</summary>
public static class UpdateProgressFile
{
    private static int Attempts => 40;
    private static TimeSpan RetryInterval => TimeSpan.FromMilliseconds(50);

    /// <summary>保存先がない場合だけ未記録とし、アクセス拒否や壊れた記録は呼出元へ伝えます。</summary>
    /// <returns>最後に公開された進捗です。初回の公開前や削除後は null です。</returns>
    public static async Task<T?> ReadOptionalAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ReadAsync<T>(path, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("The saved progress is null.");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
    }

    /// <summary>ファイルを開くときだけ競合を再確認し、取得した一つの版を最後まで読みます。</summary>
    /// <returns>確定したファイルの本文です。準備中のファイルは読みません。</returns>
    public static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using FileStream input = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(input, ContractJson.Options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>名前の置換と重なった新規オープンは、書込み側と同じ上限で再試行します。</summary>
    /// <returns>置換後も読取りを続けられるハンドルです。</returns>
    private static async Task<FileStream> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        string temporary = path + ".tmp";
        FileNotFoundException? missing = null;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            }
            catch (FileNotFoundException error) when (OperatingSystem.IsWindows()
                && (attempt == 1 || File.Exists(temporary) || File.Exists(path)))
            {
                // Windows では File.Replace 中に旧版を読めても、新たに開くと ERROR_FILE_NOT_FOUND に
                // なることがあります（https://github.com/raw-inc/Clutch-CS/issues/278）。
                // 別プロセスの Updater が既に置換を終えた場合もあるため、初回は必ず開き直します。
                // 以後は準備中か公開済みのファイルを確認できたときだけ待ち、未受付と取り違えません。
                missing = error;
                if (attempt == Attempts)
                {
                    break;
                }
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < Attempts && error is IOException or UnauthorizedAccessException
                && (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                // 共有違反と一時的なアクセス拒否は、同じ公開先を開き直します。
            }
            await Task.Delay(RetryInterval, cancellationToken).ConfigureAwait(false);
        }
        throw new IOException("The update progress could not be confirmed during replacement.", missing);
    }

    /// <summary>本文を一度書き終えてから置換だけを有限に再試行し、元の確定記録を維持します。</summary>
    /// <returns>保存の完了です。競合が解消しなければ元のOS例外を伝播します。</returns>
    public static async Task WriteAsync<T>(string path, T progress, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        string temporary = path + ".tmp";
        using (FileStream output = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(output, progress, ContractJson.Options, cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path))
                {
                    // Windowsの上書き移動はShare.Deleteを許す読取りとも競合するため、置換APIを使います。
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
                return;
            }
            catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException
                && (exception.HResult & 0xffff) is 5 or 32 or 33 or 1175 && attempt < Attempts - 1 && File.Exists(temporary))
            {
                // 1175も元・準備ファイルの名前が保持される未適用エラーです。削除や権限変更で迂回しません。
                await Task.Delay(RetryInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
