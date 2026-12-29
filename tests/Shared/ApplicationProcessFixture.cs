using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Processes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Processes;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>実アプリケーションの専用コピーと、試験で開始した実体だけを所有します。</summary>
internal sealed class ApplicationProcessFixture : IDisposable
{
    private readonly TestProcessHandles owned = new();

    /// <summary>引数なしでも動く実行物と、試験専用の終了条件を配置します。</summary>
    internal ApplicationProcessFixture(int exitCode = 0, int delayMilliseconds = 0, bool withArguments = false)
    {
        Root = Path.Combine(Path.GetTempPath(), "clutch-application-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string repository = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        string source = Path.Combine(repository, "tests", "ReArtWord.Contents.BackgroundService.Unit.Tests", "CommandLine", "FixtureHost", "bin", configuration, "net11.0");
        string suffix = string.Empty;
        if (OperatingSystem.IsWindows())
        {
            suffix = ".exe";
        }

        // 並列の別試験を後継候補へ入れないよう、実行ファイル名も分離します。
        string original = "ContentsCommandLineFixture" + suffix;
        string executable = "app-" + Guid.NewGuid().ToString("N")[..10] + suffix;
        foreach (string file in Directory.GetFiles(source))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(Root, string.Equals(name, original, StringComparison.Ordinal) ? executable
                                                                                                       : name));
        }
        File.WriteAllText(Path.Combine(Root, "application-fixture.json"), JsonSerializer.Serialize(new { exitCode, delayMs = delayMilliseconds }, ContractJson.Options));
        IReadOnlyList<string> arguments = [];
        if (withArguments)
        {
            arguments = ["--scene", "日本語 space", "quoted\"value", string.Empty];
        }
        Definition = new("fixture-app", EProcessMode.Managed, Path.Combine(Root, executable), arguments, Root,
            LogicalName: "Test application", AutomaticMonitoring: true);
    }

    /// <summary>試験以外のアプリケーションへ影響しないコピー先です。</summary>
    internal string Root
    {
        get;
    }

    /// <summary>そのまま管理APIへ登録できる定義です。</summary>
    internal ProcessDefinition Definition
    {
        get;
    }

    /// <summary>先に起動した子の設定を変えずに、Core 以外からの起動を再現します。</summary>
    /// <returns>後継のプロセスです。ハンドルはこのフィクスチャが保持し、試験終了時に解放します。</returns>
    internal Process StartSuccessor(bool changed = false)
    {
        ProcessStartInfo start = new(Definition.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root };
        foreach (string argument in Definition.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        if (changed)
        {
            start.ArgumentList.Add("--different-generation");
        }

        // 先発の子が読み取る設定ファイルや、後継の照合に使う引数は変えず、終了待ちの指定を子の環境にだけ渡します。
        start.Environment["CLUTCH_TEST_WAIT_FOR_RELEASE"] = bool.TrueString;
        Process process = Process.Start(start) ?? throw new IOException("試験用の後継を起動できません。");
        _ = owned.Own(process);
        return process;
    }

    /// <summary>起動回ごとのOS識別子と実際の引数を読みます。</summary>
    /// <returns>原子的に完成した起動記録だけです。</returns>
    internal string[][] Starts()
    {
        return Directory.GetFiles(Root, "*.started").Select(path =>
        {
            string[] entry = PublishedFixtureFile.ReadAllLines(path);
            ProcessIdentity identity = JsonSerializer.Deserialize<ProcessIdentity>(entry[0], ContractJson.Options) ?? throw new InvalidDataException("起動記録にプロセス識別情報がありません。");
            owned.Capture(identity);
            return new[] { identity.ProcessId.ToString(CultureInfo.InvariantCulture), identity.StartedAt.ToString("O", CultureInfo.InvariantCulture) }.Concat(entry.Skip(1)).ToArray();
        }).ToArray();
    }

    /// <summary>終了の合図を待つ試験アプリケーションに通常終了を通知します。</summary>
    internal void Release()
    {
        _ = Starts();
        File.WriteAllText(Path.Combine(Root, "release"), string.Empty);
    }

    /// <summary>試験と後片付けの両方が失敗したときも、最初の例外を報告します。</summary>
    /// <returns>試験プロセスを回収するまでの処理です。</returns>
    internal static async Task RunAsync(Func<ApplicationProcessFixture, Task> test, int delayMilliseconds, int exitCode = 0)
    {
        Exception? original = null;
        IOException? cleanup = null;
        try
        {
            using ApplicationProcessFixture app = new(exitCode, delayMilliseconds);
            original = await Record.ExceptionAsync(() => test(app)).ConfigureAwait(false);
        }
        catch (IOException error) when (original is not null)
        {
            cleanup = error;
        }
        if (original is not null && cleanup is not null)
        {
            throw new AggregateException("The test and its application cleanup both failed.", original, cleanup);
        }
        if (original is not null)
        {
            ExceptionDispatchInfo.Throw(original);
        }
    }

    /// <summary>起動記録の公開前に試験が中断した場合も、この配置から起動した実体だけを回収します。</summary>
    public void Dispose()
    {
        int published = -1;
        int tracked = 0;
        bool stopped = false;
        Exception? error = null;
        try
        {
            try
            {
                CaptureOutstanding();
                published = Starts().Length;
            }
            finally
            {
                tracked = owned.Identities.Count;
                owned.Dispose();
            }
            stopped = true;
            TestProcessDirectory.Delete(Root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error = exception;
        }
        if (error is not null)
        {
            throw new IOException($"Application cleanup failed: executable={Definition.ExecutablePath}, published={published}, tracked={tracked}, stopped={stopped}.", error);
        }
    }

    /// <summary>別プロセスの Core が起動して、応答も起動記録もまだ届いていない子を探します。</summary>
    private void CaptureOutstanding()
    {
        // Unix では子が実行中でもファイルを削除できます。実行パスを確認できるうちに、専用コピーのハンドルを確保します。
        string executable = Definition.ExecutablePath;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase
                                                                  : StringComparison.Ordinal;
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            if (!IsFixtureProcess(process, executable, comparison))
            {
                process.Dispose();
                continue;
            }
            _ = owned.Own(process);
        }
    }

    /// <summary>列挙後に終了した実体や、別の配置にある同名のプロセスは回収しません。</summary>
    /// <returns>停止対象のハンドルで専用コピーの実行を確認できた場合は true です。</returns>
    private static bool IsFixtureProcess(Process process, string executable, StringComparison comparison)
    {
        try
        {
            _ = process.SafeHandle;
            return !process.HasExited && string.Equals(ProcessExecutable.GetPath(process), executable, comparison);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
