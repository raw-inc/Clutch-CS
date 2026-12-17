using System.Security.AccessControl;
using System.Security.Principal;

namespace ReArtWord.Contents.BackgroundService.Tests.Shared;

/// <summary>インストール先と既存ファイルのアクセス権を、試験を実行するユーザーが変更できるようにします。</summary>
internal static class InstallationTestDirectory
{
    /// <summary>Windows では TEMP の権限を引き継がず、試験用のフォルダーとその配下だけに権限を付けます。</summary>
    /// <returns>新しい試験用フォルダーの絶対パスです。</returns>
    internal static string Create(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Directory.CreateDirectory(path).FullName;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new InvalidOperationException("The test user has no SID.");
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        DirectoryInfo directory = new(path);
        directory.Create(security);
        return directory.FullName;
    }
}
