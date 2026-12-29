using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using ReArtWord.Contents.BackgroundService.ClientHost.Networking;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Updates.Client;
using ReArtWord.Contents.BackgroundService.Infrastructure.Installation;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;

namespace ReArtWord.Contents.BackgroundService.ClientHost;

/// <summary>保存先のロックを所有する間だけ、手動起動元からの照会に応答します。</summary>
internal sealed class ClientHostInstance(ClientHostOptions options)
{
    private static string ChallengeHeader => "X-Clutch-Launch-Challenge";
    private static string ProofHeader => "X-Clutch-Launch-Proof";
    private string OwnerPath => Path.Combine(options.StateDirectory, "host.owner");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    /// <summary>保存先の排他を維持し、共有違反以外の入出力エラーはそのまま通知します。</summary>
    /// <returns>取得したロック、手動起動で別の所有者がいる場合だけ null です。</returns>
    internal FileStream? Acquire()
    {
        string path = Path.Combine(options.StateDirectory, "host.lock");
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when (options.AppearancePath is not null && Contended(error) && File.Exists(path))
        {
            return null;
        }
    }

    /// <summary>この OS で排他取得に失敗したときのエラーを判別します。</summary>
    /// <returns>共有違反またはロックの競合なら true です。</returns>
    private static bool Contended(IOException error)
    {
        if (OperatingSystem.IsWindows())
        {
            return (error.HResult & 0xffff) == 32;
        }
        if (OperatingSystem.IsMacOS())
        {
            return error.HResult == 35;
        }
        return error.HResult == 11;
    }

    /// <summary>host.lock は読み取りも排他するため、今回の照合用の鍵だけを隣に置きます。</summary>
    /// <returns>ロックの解放前に閉じると削除されるファイルです。</returns>
    internal FileStream CreateOwnerFile()
    {
        // 異常終了で残ったファイルの内容やアクセス権は再利用しません。
        File.Delete(OwnerPath);
        FileStreamOptions settings = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read, Options = FileOptions.DeleteOnClose };
        if (!OperatingSystem.IsWindows())
        {
            settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return new FileStream(OwnerPath, settings);
    }

    /// <summary>待受の開始後に初めて照合できるようにします。</summary>
    internal void Publish(FileStream owner)
    {
        owner.Write(key);
        owner.Flush();
    }

    /// <summary>直接接続した起動元だけに、保存先や鍵を公開せず稼働実体を証明します。</summary>
    /// <returns>更新処理でも使用する既存の稼働情報です。</returns>
    internal ClientUpdateHealth Health(HttpContext context)
    {
        ClientUpdateHealth health = Updates.ClientUpdateLauncher.Health;
        string kernelIdentity = "linuxStart";
        if (health.Process.LinuxStart is not null && !context.Request.Query.ContainsKey(kernelIdentity))
        {
            health = health with { Process = health.Process with { LinuxStart = null } };
        }
        string format = "N";
        if (context.Request.Headers.TryGetValue(ChallengeHeader, out StringValues value) && Guid.TryParseExact(value, format, out Guid challenge)
            && context.Request.Headers.Origin.Count == 0 && ClientHttpPolicy.ViewerAddress(context) is { } address && IPAddress.IsLoopback(address))
        {
            context.Response.Headers[ProofHeader] = Convert.ToHexString(Proof(key, challenge, health));
        }
        return health;
    }

    /// <summary>要求した保存先と待受 URL、今回の照会、応答した実体を一緒に照合します。</summary>
    /// <returns>この起動中だけ有効な照合値です。</returns>
    private byte[] Proof(byte[] secret, Guid challenge, ClientUpdateHealth health)
    {
        string state = Path.TrimEndingDirectorySeparator(options.StateDirectory);
        if (OperatingSystem.IsWindows())
        {
            state = state.ToUpperInvariant();
        }
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { state, options.Listen, challenge, health }, ContractJson.Options);
        return HMACSHA256.HashData(secret, data);
    }

    /// <summary>同一の実行ファイルで別の保存先を配信中でも、指定された所有者だけを受け付けます。</summary>
    /// <returns>ロック所有者と HTTP 応答の照合です。</returns>
    internal async Task VerifyAsync(int? launchedProcessId, CancellationToken cancellationToken = default)
    {
        byte[] secret = ReadKey();
        Guid challenge = Guid.NewGuid();
        using HttpClientHandler handler = new() { AllowAutoRedirect = false, UseProxy = false, CheckCertificateRevocationList = true };
        using HttpClient http = new(handler, disposeHandler: false) { Timeout = InstallationDefaults.RequestTimeout, MaxResponseContentBufferSize = 16384 };
        http.DefaultRequestHeaders.Add(ChallengeHeader, challenge.ToString("N"));
        using HttpResponseMessage response = await http.GetAsync(new Uri(options.Listen, "client/health"), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        ClientUpdateHealth? health = await response.Content.ReadFromJsonAsync<ClientUpdateHealth>(ContractJson.Options, cancellationToken).ConfigureAwait(false);
        if (health is null || (launchedProcessId.HasValue && launchedProcessId.Value != health.Process.ProcessId)
            || !response.Headers.TryGetValues(ProofHeader, out IEnumerable<string>? proofs)
            || !CryptographicOperations.FixedTimeEquals(Proof(secret, challenge, health), Convert.FromHexString(proofs.Single())))
        {
            throw new InvalidDataException("The responding client does not own the requested profile and URL.");
        }
        using Process process = Process.GetProcessById(health.Process.ProcessId);
        using FileStream? available = Acquire();
        if (available is not null || !CryptographicOperations.FixedTimeEquals(secret, ReadKey())
            || Environment.ProcessPath is not string executable || !string.Equals(executable, ProcessExecutable.GetPath(process), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The active client changed during verification.");
        }
    }

    /// <summary>書き込み中や破損した所有情報を使いません。</summary>
    /// <returns>現在の起動に対応する固定長の鍵です。</returns>
    private byte[] ReadKey()
    {
        using FileStream file = new(OwnerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length != key.Length)
        {
            throw new InvalidDataException("The client is not ready.");
        }
        byte[] secret = new byte[key.Length];
        file.ReadExactly(secret);
        return secret;
    }
}
