using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace EveSharper.Launcher;

// Launchers before Sharper's start-client ran the client in their own AppContainer, named from the install folder, and
// granted it the client folder, its cache and settings folders, the relay folder and the bundled runtime. Sharper's
// start-client uses its own container, named from the client folder, so the old grants are stale: this takes them back
// once per install folder and deletes the old container's profile.
[SupportedOSPlatform("windows")]
internal static class OldClientContainer
{
    internal const string DoneFile = "old-client-container-released";

    [DllImport("userenv", CharSet = CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("userenv", CharSet = CharSet.Unicode)] static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32")] static extern IntPtr FreeSid(IntPtr sid);

    internal static string NameFor(string root) => "EveSharper.Client." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())))[..24];

    // Where Sharper's start-client keeps its record of the client folder's kept grant: its container is named from the
    // client folder as the old one was from the install folder. Checks point the folder elsewhere.
    internal static string StartClientState { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "start-client");

    internal static string StartClientRecord(string client) => Path.Combine(StartClientState, NameFor(client) + ".grants");

    internal static SecurityIdentifier SidFor(string root)
    {
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(NameFor(root), out var raw));
        try { return new SecurityIdentifier(raw); }
        finally { FreeSid(raw); }
    }

    // Every folder or file an earlier launcher granted to its container.
    internal static IEnumerable<string> GrantedPaths(string root, string client, string runtime)
    {
        string tq = Path.Combine(client, "tq");
        yield return client;
        yield return tq;
        yield return Path.Combine(client, "ResFiles");
        yield return Path.Combine(client, "index_tranquility.txt");
        yield return Path.Combine(tq, "cache");
        if (Directory.Exists(tq))
            foreach (var settings in Directory.EnumerateDirectories(tq, "settings_EveSharper*")) yield return settings;
        string relay = Path.Combine(root, "relay");
        if (Directory.Exists(relay))
            foreach (var folder in Directory.EnumerateDirectories(relay)) yield return folder;
        yield return runtime;
    }

    internal static void Release(string root, string client, string runtime, IProgress<string> progress)
    {
        string done = Path.Combine(root, DoneFile);
        if (File.Exists(done)) return;
        string name = NameFor(root);
        // Only the container whose SID derives from this folder's name is the old launcher's; other grants stay.
        var sid = SidFor(root);
        bool reported = false;
        foreach (string path in GrantedPaths(root, client, runtime))
        {
            FileSystemInfo? item = Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : null;
            if (item is null ||(item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            FileSystemSecurity acl = item is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            if (!acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(sid)))
                continue;
            if (!reported) { progress.Report("Taking back the folder permissions an earlier launcher gave the EVE client…"); reported = true; }
            acl.PurgeAccessRules(sid);
            // Windows takes the old grant back from everything below the folder that inherited it.
            if (item is DirectoryInfo folder) folder.SetAccessControl((DirectorySecurity)acl);
            else ((FileInfo)item).SetAccessControl((FileSecurity)acl);
        }
        // 0x80070002: no such profile (a launcher that never started a client here).
        int result = DeleteAppContainerProfile(name);
        if (result < 0 && result != unchecked((int)0x80070002)) Marshal.ThrowExceptionForHR(result);
        PlayerAssets.ReplaceClientFile(done, Encoding.ASCII.GetBytes(name));
    }
}
