using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EveSharper.Launcher;

// Files and folders only this Windows user can open: the world folder (sharper.env with the database password, the TLS
// key, Sharper's private files), the move's database dump, saved passwords and the .NET SDK that builds the tools. Their
// access list does not inherit from the folder they are in, so an install in a folder other users can open (a shared
// drive, Public) gives those users none of them; the one entry grants this user everything, and what is made inside a
// private folder inherits it. A new folder or file is made with that list, so it is never open to others, not even for
// a moment. Elsewhere than Windows they are plain files and folders.
internal static class PrivateAccess
{
    [SupportedOSPlatform("windows")]
    static SecurityIdentifier User => WindowsIdentity.GetCurrent().User ?? throw new IOException("Windows names no user for the launcher.");

    // Makes the folder private, creating it so when it does not exist. What already inherits in it gets the same list.
    internal static void Folder(string path)
    {
        if (OperatingSystem.IsWindows()) WindowsFolder(path);
        else Directory.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    static void WindowsFolder(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(User, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var folder = new DirectoryInfo(path);
        if (folder.Exists) folder.SetAccessControl(security);
        else
        {
            if (folder.Parent is { Exists: false } parent) parent.Create();
            folder.Create(security);
        }
    }

    // Writes the file whole through a private staging file, so the file is private from its first byte.
    internal static void ReplaceFile(string path, byte[] bytes)
    {
        if (OperatingSystem.IsWindows()) WindowsReplaceFile(path, bytes);
        else PlayerAssets.ReplaceClientFile(path, bytes);
    }

    [SupportedOSPlatform("windows")]
    static void WindowsReplaceFile(string path, byte[] bytes)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(User, FileSystemRights.FullControl, AccessControlType.Allow));
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileInfo(staging).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData,
                FileShare.None, 4096, FileOptions.None, security))
                output.Write(bytes);
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Whether only this user is granted anything on the path. `own`: the path's list is its own, not inherited.
    [SupportedOSPlatform("windows")]
    internal static bool IsPrivate(string path, bool own)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        return (!own || security.AreAccessRulesProtected) && rules.Length > 0 &&
            rules.All(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(User));
    }
}
