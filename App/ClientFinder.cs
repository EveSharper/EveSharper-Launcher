using System.IO;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// The EVE client a player already put in an install folder, so the launcher uses it instead of downloading it again: an
// unpacked client folder at any depth (a folder holding tq/start.ini) or the client archive under any name (found by its
// pinned size; its SHA-256 is checked before it is used). The scan stays cheap: at most MaxDepth folders deep and
// MaxFolders folders in all, never through a link, never into the launcher's own folders or into a client's own files.
internal static class ClientFinder
{
    // The client folder found in place, relative to the install folder, once its files have passed the check.
    internal const string RecordFile = "client-folder.txt";
    const int MaxDepth = 6, MaxFolders = 20000;
    // The launcher's own folders at the top of an install folder: its client, runtime, Sharper and world, and what
    // removal set aside. None of them holds a client the player put there.
    static readonly string[] Own = ["client", PlayerWorld.RuntimeFolder, NativeTools.Folder, NativeTools.SdkFolder,
        SharperSource.FetchedFolder, "world", OldInstall.SupportFolder, SetupRemoval.RemovedFolder, ToolLog.Folder];
    // A client the launcher is still unpacking ("client.<guid>").
    static readonly Regex Staged = new(@"^client\.[0-9a-f]{32}\z", RegexOptions.IgnoreCase);

    // Clients: folders of build 3724492, shallowest first. Rejected: folders holding another build or a linked path, with
    // the reason. Archives: files with the client archive's exact size.
    internal sealed record Found(IReadOnlyList<string> Clients, IReadOnlyList<(string Folder, string Reason)> Rejected,
        IReadOnlyList<string> Archives)
    {
        internal IEnumerable<string> Paths => Clients.Concat(Rejected.Select(r => r.Folder)).Concat(Archives);
    }

    // archive: the client archive whose size marks a found archive (checks use a small one).
    internal static Found Scan(string root, PlayerAssets.Archive? archive = null)
    {
        long size = (archive ?? PlayerAssets.Client).Bytes;
        root = Path.GetFullPath(root);
        var clients = new List<string>();
        var rejected = new List<(string, string)>();
        var archives = new List<string>();
        var queue = new Queue<(DirectoryInfo Folder, int Depth)>();
        queue.Enqueue((new DirectoryInfo(root), 0));
        for (int visited = 0; queue.Count > 0 && visited < MaxFolders; visited++)
        {
            var (folder, depth) = queue.Dequeue();
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (entry is FileInfo file)
                    {
                        if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) && file.Length == size)
                            archives.Add(file.FullName);
                        continue;
                    }
                    if (depth == 0 && (Own.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) || Staged.IsMatch(entry.Name))) continue;
                    if (File.Exists(Path.Combine(entry.FullName, "tq", "start.ini")))
                    {
                        try
                        {
                            if (PlayerAssets.MatchesBuild(entry.FullName)) clients.Add(entry.FullName);
                            else rejected.Add((entry.FullName, $"{Relative(root, entry.FullName)} is not EVE build 3724492 (its tq\\start.ini names build {PlayerAssets.BuildOf(entry.FullName) ?? "none"})."));
                        }
                        catch (InvalidDataException error) { rejected.Add((entry.FullName, error.Message)); }
                        continue;
                    }
                    if (depth + 1 < MaxDepth) queue.Enqueue(((DirectoryInfo)entry, depth + 1));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new(clients, rejected, archives.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    internal static string Relative(string root, string path) => Path.GetRelativePath(root, path);

    // The client folder recorded for this install folder, or null: one found in place inside it (recorded relative to it),
    // or one the player chose outside it, such as their own EVE install (client use; recorded as its full path).
    internal static string? Recorded(string root)
    {
        string record = Path.Combine(root, RecordFile);
        if (!File.Exists(record)) return null;
        string text = File.ReadAllText(record).Trim();
        if (Path.IsPathFullyQualified(text))
        {
            string chosen = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
            if (Inside(root, chosen) || Holds(chosen, root))
                throw new InvalidDataException($"{record} names a folder that is not outside the install folder.");
            CheckChosen(chosen);
            return chosen;
        }
        string path = Path.GetFullPath(Path.Combine(root, text));
        if (text.Length == 0 || Path.IsPathRooted(text) || Same(path, root))
            throw new InvalidDataException($"{record} does not name a folder inside the install folder.");
        PlayerAssets.CheckClientPath(root, path);
        return path;
    }

    // Whether the record names a client folder the player chose outside the install folder: theirs, so the launcher never
    // moves, unpacks into or deletes it.
    internal static bool Chosen(string root) =>
        File.Exists(Path.Combine(root, RecordFile)) && Path.IsPathFullyQualified(File.ReadAllText(Path.Combine(root, RecordFile)).Trim());

    static bool Same(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    // A folder strictly inside the install folder.
    internal static bool Inside(string root, string folder) =>
        Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(folder)) is var relative && relative != "." && !Path.IsPathRooted(relative) &&
        relative.Split(Path.DirectorySeparatorChar)[0] != "..";

    // A folder that is the other one or holds it.
    internal static bool Holds(string folder, string other) => Same(folder, other) || Inside(folder, other);

    // A client folder the player chose outside the install folder: start-client refuses a client reached through a link, so
    // the folder may not be one, nor may the path to its tq\start.ini go through one (as for a client inside the folder).
    internal static void CheckChosen(string folder)
    {
        if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{folder} is a link to another folder. Choose the client folder it links to instead.");
        PlayerAssets.CheckClientPath(folder, Path.Combine(folder, "tq", "start.ini"));
    }

    // A client inside the install folder is recorded relative to it; one the player chose elsewhere, by its full path.
    internal static void Record(string root, string folder) =>
        PlayerAssets.ReplaceClientFile(Path.Combine(root, RecordFile), System.Text.Encoding.UTF8.GetBytes(
            Inside(root, folder) ? Relative(root, folder) : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))));
}
