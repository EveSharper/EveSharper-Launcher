using System.IO;
using System.Text.Json;

namespace EveSharper.Launcher;

// Rename within the installation volume. Downloads, unrelated root files and shared runtimes stay in place.
internal static class SetupRemoval
{
    internal const string MarkerFile = ".evesharper-world", Marker = "EveSharper world 2", ReadyFile = "world-ready";
    // Where a removal sets the removed parts aside before they go to the Recycle Bin.
    internal const string RemovedFolder = "Removed setups";

    static string RemovedMarker(string root, bool server) => Path.Combine(root, server ? ".server-removed" : ".client-removed");
    static string Pending(string root) => Path.Combine(root, ".removal-pending.json");
    // This launcher's folder: marked as its own, or converted from the released launcher's and not yet committed
    // (OldInstall.Commit), which both launchers still use.
    internal static bool Claimed(string root) => Marked(root) || OldInstall.Converted(root);
    // Marked as this launcher's alone; the released launcher refuses the folder.
    internal static bool Marked(string root) => File.Exists(Path.Combine(root, MarkerFile)) &&
        File.ReadAllText(Path.Combine(root, MarkerFile)) == Marker;
    internal static bool Removed(string root, bool server) => File.Exists(RemovedMarker(root, server)) || File.Exists(Pending(root));
    internal static bool PendingRemoval(string root) => File.Exists(Pending(root));
    // The server is Sharper's fetched source, its native tools and the commit they came from, the SDK that built them and the setup record; the database is the world folder
    // and its Docker volume.
    internal static bool HasServer(string root) => Directory.Exists(root) && (File.Exists(Path.Combine(root, "server-installed")) ||
        File.Exists(Path.Combine(root, ReadyFile)) || Directory.Exists(Path.Combine(root, NativeTools.Folder)) || Directory.Exists(Path.Combine(root, NativeTools.SdkFolder)) ||
        Directory.Exists(Path.Combine(root, SharperSource.FetchedFolder)));
    internal static bool HasDatabase(string root) => File.Exists(Path.Combine(root, "world", "sharper.env")) || File.Exists(Path.Combine(root, "world", "static.evescache"));
    internal static bool CanRemoveClient(string root) => (!Removed(root, false) && (Directory.Exists(PlayerAssets.ClientIn(root)) || ClientFinder.Chosen(root))) ||
        File.Exists(Pending(root)) || Directory.Exists(Path.Combine(root, "client-profile"));
    internal static bool DatabaseRemoved(string root) => File.Exists(Path.Combine(root, ".database-removed"));

    // While Connect clients run from a folder, every launcher process with clients open there holds clients.lock shared,
    // with the clients' route written in it. Actions that take world.lock find it free first; another process connecting
    // to the same world attaches to those clients instead.
    internal const string ClientsLockFile = "clients.lock";
    internal const string ClientsOpenMessage = "EVE is open from this folder. Close it, then try again.";

    // The route of the Connect clients open from this folder in any launcher process, or null when none is open.
    // Callers hold world.lock, so no process starts or stops holding the file meanwhile.
    internal static string? OpenClients(string root)
    {
        string path = Path.Combine(root, ClientsLockFile);
        try
        {
            using var probe = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return reader.ReadToEnd();
        }
    }

    // Holds clients.lock for this process's Connect clients; the first holder writes the route. Callers hold world.lock.
    internal static FileStream HoldClients(string root, string? route)
    {
        var hold = new FileStream(Path.Combine(root, ClientsLockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (route == null) return hold;
        try
        {
            hold.SetLength(0);
            hold.Write(System.Text.Encoding.UTF8.GetBytes(route));
            hold.Flush(true);
            return hold;
        }
        catch { hold.Dispose(); throw; }
    }

    [Flags]
    internal enum Parts { None = 0, Client = 1, Server = 2, Database = 4 }
    internal sealed record Removal(Guid Id, bool Server, bool Database, string ClientFolder, bool? Client = null)
    {
        public Parts Selection() => ((Client ?? !Server) ? Parts.Client : Parts.None) |
            (Server ? Parts.Server : Parts.None) | (Database ? Parts.Database : Parts.None);
    }

    static Removal? ReadPending(string root)
    {
        string path = Pending(root);
        PlayerAssets.CheckClientPath(root, path);
        if (!File.Exists(path)) return null;
        var plan = JsonSerializer.Deserialize<Removal>(File.ReadAllBytes(path));
        // The client folder is the launcher's own, an earlier launcher's, or one the player already had inside the folder.
        if (plan == null || plan.Id == Guid.Empty || plan.ClientFolder is null || Path.IsPathRooted(plan.ClientFolder) ||
            plan.ClientFolder.Split('\\', '/').Any(part => part is "" or "..") || plan.Selection() == Parts.None) throw new InvalidDataException("This installation’s pending removal record is invalid.");
        return plan;
    }

    internal static Parts PendingParts(string root) => ReadPending(root)?.Selection() ?? Parts.None;
    internal static Parts AvailableParts(string root, bool hosted)
    {
        if (!Claimed(root)) return Parts.None;
        var pending = PendingParts(root);
        if (pending != Parts.None) return hosted || pending == Parts.Client ? pending : Parts.None;
        var parts = CanRemoveClient(root) ? Parts.Client : Parts.None;
        if (hosted && HasServer(root)) parts |= Parts.Server;
        if (hosted && HasDatabase(root)) parts |= Parts.Database;
        return parts;
    }

    internal static void Installed(string root, bool server)
    {
        if (File.Exists(Pending(root))) throw new IOException("Finish the interrupted removal in Settings first.");
        File.Delete(RemovedMarker(root, server));
        if (server) File.Delete(Path.Combine(root, ".database-removed"));
        PlayerAssets.ReplaceClientFile(Path.Combine(root, server ? "server-installed" : "client-installed"), "3724492"u8.ToArray());
    }

    internal static string Remove(string root, Parts selection)
    {
        using var removal = Begin(root, selection);
        return removal.Finish();
    }

    // Takes world.lock and validates the selection; the lock is held until the removal is disposed, so whatever the
    // caller deletes before Finish (the world's Docker volume) is deleted only for a removal that is going ahead.
    internal static Begun Begin(string root, Parts selection)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string drive = Path.GetPathRoot(root)!;
        if (root == drive) throw new IOException("Choose a dedicated installation folder.");
        PlayerAssets.CheckClientPath(drive, root);
        if (!Claimed(root)) throw new IOException("This folder is not a managed EveSharper installation.");
        var operation = new FileStream(Begun.Local(root, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (OpenClients(root) != null) throw new IOException(ClientsOpenMessage);
            var existing = ReadPending(root);
            if (selection == Parts.None || (selection & AvailableParts(root, true)) != selection ||
                (existing != null && selection != existing.Selection()))
                throw new IOException("The available components changed. Reopen Remove installation and review the selection.");
            // A removal changes what the released launcher uses, so a converted folder becomes this launcher's alone first.
            OldInstall.Commit(root);
            return new(operation, root, selection, existing);
        }
        catch { operation.Dispose(); throw; }
    }

    internal sealed class Begun : IDisposable
    {
        readonly FileStream operation;
        readonly string root;
        readonly Parts selection;
        readonly Removal? existing;

        internal Begun(FileStream operation, string root, Parts selection, Removal? existing) =>
            (this.operation, this.root, this.selection, this.existing) = (operation, root, selection, existing);

        public void Dispose() => operation.Dispose();

        internal static string Local(string root, string part)
        {
            string path = Path.GetFullPath(Path.Combine(root, part));
            PlayerAssets.CheckClientPath(root, path);
            return path;
        }

        // Moves the selected parts aside and sends them to the Recycle Bin, still under the lock Begin took.
        internal string Finish() => Move(root, selection, existing);
    }

    static string Move(string root, Parts selection, Removal? existing)
    {
        string Local(string part) => Begun.Local(root, part);
        bool resume = existing != null;
        bool server = selection.HasFlag(Parts.Server), database = selection.HasFlag(Parts.Database), client = selection.HasFlag(Parts.Client);
        string pending = Local(".removal-pending.json");
        // A client the player chose outside this folder is theirs: removal forgets it (its record goes) and moves none of its
        // files, so the plan names only the launcher's own client folder.
        var plan = existing ?? new Removal(Guid.NewGuid(), server, database,
            ClientFinder.Chosen(root) ? "client" : Path.GetRelativePath(root, PlayerAssets.ClientIn(root)), client);

        var names = new List<string>();
        if (server) names.AddRange([SharperSource.FetchedFolder, NativeTools.Folder, SharperCommit.File, NativeTools.SdkFolder, ReadyFile, "server-installed"]);
        if (database) names.AddRange(["world", "local-accounts.json", "account-passwords", "owner.dat"]);
        if (client)
        {
            // Moving these known game trees also works when the original client was unpacked directly in the root.
            foreach (string name in new[] { "index_tranquility.txt", "index_singularity.txt", "ResFiles", "tq" })
                names.Add(Path.Combine(plan.ClientFolder, name));
            names.AddRange(["client-profile", "client-installed", ClientFinder.RecordFile]);
        }
        string backup = Local(Path.Combine(RemovedFolder, plan.Id.ToString("N")));
        var moves = names.Select(part => (From: Local(part), To: Local(Path.Combine(backup, part)))).ToArray();
        Directory.CreateDirectory(backup);
        if (!resume) PlayerAssets.ReplaceClientFile(pending, JsonSerializer.SerializeToUtf8Bytes(plan));
        foreach (var (from,to) in moves)
        {
            bool directory = Directory.Exists(from);
            if (!directory && !File.Exists(from)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (directory) Directory.Move(from,to);
            else File.Move(from,to);
        }
        if (client) PlayerAssets.ReplaceClientFile(RemovedMarker(root, false), "1"u8.ToArray());
        if (server) PlayerAssets.ReplaceClientFile(RemovedMarker(root, true), "1"u8.ToArray());
        if (database) PlayerAssets.ReplaceClientFile(Local(".database-removed"), "1"u8.ToArray());
        File.Delete(pending);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(backup,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
            // The folders the removal emptied go too: the client's own folder and the one holding removed setups.
            if (client && plan.ClientFolder != ".") DeleteIfEmpty(Local(plan.ClientFolder));
            DeleteIfEmpty(Path.GetDirectoryName(backup)!);
            return "Removed setup files were sent to the Recycle Bin.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return "Removal complete. Windows could not recycle all the files. Remaining files are in " + backup;
        }
    }

    static void DeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
