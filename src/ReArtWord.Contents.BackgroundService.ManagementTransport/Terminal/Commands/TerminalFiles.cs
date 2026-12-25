using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>受付記録を一時ファイルへ書き切り、プロセスの起動より先に公開します。</summary>
public static class TerminalFiles
{
    /// <summary>保存先のユーザー専用ディレクトリを準備します。</summary>
    /// <returns>端末の実行記録だけを置くパスです。</returns>
    public static string Root(string directory)
    {
        string path = Path.Combine(directory, "terminal-operations");
        if (OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(path))
            {
                using WindowsIdentity current = WindowsIdentity.GetCurrent();
                DirectorySecurity access = new();
                access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                access.AddAccessRule(new FileSystemAccessRule(current.User!, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(path).Create(access);
            }
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    /// <summary>新規の受付は既存の記録を上書きしません。出力本文とコマンド引数は記録対象外です。</summary>
    public static void Write<T>(string path, T value, bool replace = false)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, ContractJson.Options);
                stream.Flush(true);
            }
            File.Move(temporary, path, replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>読めない記録を未受付には戻しません。</summary>
    /// <returns>保存された操作記録です。</returns>
    public static T Read<T>(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, ContractJson.Options) ?? throw new InvalidDataException("Missing terminal receipt.");
    }
}
