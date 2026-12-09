using System.IO;
using System.Text.Json;

namespace EveSharper.Launcher;

// Rename within the installation volume. Downloads, unrelated root files and shared runtimes stay in place.
internal static class SetupRemoval
{
    internal static string? SavedDatabaseMode(string folder)
    {
        string record = Path.Combine(folder, "postgres-world.json");
        if (!File.Exists(record))
            return File.Exists(Path.Combine(folder, "pgdata", "PG_VERSION")) ? "portable" : null;
        using var state = JsonDocument.Parse(File.ReadAllBytes(record));
        if (state.RootElement.TryGetProperty("Mode", out var mode) && mode.GetString() is "portable" or "docker")
            return mode.GetString();
        throw new InvalidDataException("This world's database settings could not be read.");
    }

    static string Marker(string root, bool server) => Path.Combine(root, server ? ".server-removed" : ".client-removed");
    static string Pending(string root) => Path.Combine(root, ".removal-pending.json");
    internal static bool Claimed(string root) => File.Exists(Path.Combine(root, ".evesharper-world")) &&
        File.ReadAllText(Path.Combine(root, ".evesharper-world")) == "EveSharper world 1";
    internal static bool Removed(string root, bool server) => File.Exists(Marker(root, server)) || File.Exists(Pending(root));
    internal static bool PendingRemoval(string root) => File.Exists(Pending(root));
    internal static bool HasServer(string root) => Directory.Exists(root) && (File.Exists(Path.Combine(root, "server-installed")) || Directory.EnumerateFiles(root, "ready-*")
        .Any(file => Version.TryParse(Path.GetFileName(file)[6..], out _)));
    internal static bool CanRemoveClient(string root) => (!Removed(root, false) && Directory.Exists(PlayerAssets.ClientIn(root))) ||
        File.Exists(Pending(root)) || Directory.Exists(Path.Combine(root, "client-profile"));
    internal static bool DatabaseRemoved(string root) => File.Exists(Path.Combine(root, ".database-removed"));

    [Flags]
    internal enum Parts { None = 0, Client = 1, Server = 2, Database = 4 }
    sealed record Removal(Guid Id, bool Server, bool Database, string ClientFolder, bool? Client = null)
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
        if (plan == null || plan.Id == Guid.Empty || plan.ClientFolder is not ("." or "client" or "EVE Online - 3724492") ||
            plan.Selection() == Parts.None) throw new InvalidDataException("This installation’s pending removal record is invalid.");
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
        if (hosted && SavedDatabaseMode(root) == "portable") parts |= Parts.Database;
        return parts;
    }

    internal static void Installed(string root, bool server)
    {
        if (File.Exists(Pending(root))) throw new IOException("Finish the interrupted removal in Settings first.");
        File.Delete(Marker(root, server));
        if (server) File.Delete(Path.Combine(root, ".database-removed"));
        PlayerAssets.ReplaceClientFile(Path.Combine(root, server ? "server-installed" : "client-installed"), "3724492"u8.ToArray());
    }

    internal static string Remove(string root, Parts selection)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string drive = Path.GetPathRoot(root)!;
        if (root == drive) throw new IOException("Choose a dedicated installation folder.");
        PlayerAssets.CheckClientPath(drive, root);
        if (!Claimed(root)) throw new IOException("This folder is not a managed EveSharper installation.");
        string Local(string part)
        {
            string path = Path.GetFullPath(Path.Combine(root, part));
            PlayerAssets.CheckClientPath(root, path);
            return path;
        }
        using var operation = new FileStream(Local("world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var existing = ReadPending(root);
        bool resume = existing != null;
        if (selection == Parts.None || (selection & AvailableParts(root, true)) != selection ||
            (resume && selection != existing!.Selection()))
            throw new IOException("The available components changed. Reopen Remove installation and review the selection.");
        bool server = selection.HasFlag(Parts.Server), database = selection.HasFlag(Parts.Database), client = selection.HasFlag(Parts.Client);
        using var dbLock = (server || database) ? new FileStream(Local(".postgres.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        string pending = Local(".removal-pending.json");
        var plan = existing ?? new Removal(Guid.NewGuid(), server, database, Path.GetRelativePath(root, PlayerAssets.ClientIn(root)), client);
        if (database && (File.Exists(Local("pgdata/postmaster.pid")) ||
            (!resume && SavedDatabaseMode(root) != "portable")))
            throw new IOException("Only a stopped portable database in this installation can be removed.");
        using var updateLock = server && Directory.Exists(Local("server")) ?
            new FileStream(Local("server/update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;

        var names = new List<string>();
        if (server)
        {
            string versions = Local("server/versions");
            if (Directory.Exists(versions))
                foreach (string dir in Directory.EnumerateDirectories(versions))
                    if (Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) names.Add(Path.GetRelativePath(root, dir));
            names.Add("server/active.json");
            names.AddRange(Directory.EnumerateFiles(root, "ready-*").Where(f => Version.TryParse(Path.GetFileName(f)[6..], out _)).Select(f => Path.GetFileName(f)!));
            names.Add("share-address.txt");
            names.Add("server-installed");
        }
        if (database) names.AddRange(["pgdata", "player.store", "postgres-world.json", "local-accounts.json",
            "account-passwords", "account-setup-v2", "account-owner.pending", "login.dat"]);
        if (client)
        {
            // Moving these known game trees also works when the original client was unpacked directly in the root.
            foreach (string name in new[] { "index_tranquility.txt", "index_singularity.txt", "ResFiles", "tq" })
                names.Add(Path.Combine(plan.ClientFolder, name));
            names.AddRange(["client-profile", "client-installed"]);
        }
        string backup = Local(Path.Combine("Removed setups", plan.Id.ToString("N")));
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
        if (client) PlayerAssets.ReplaceClientFile(Marker(root, false), "1"u8.ToArray());
        if (server) PlayerAssets.ReplaceClientFile(Marker(root, true), "1"u8.ToArray());
        if (database) PlayerAssets.ReplaceClientFile(Local(".database-removed"), "1"u8.ToArray());
        File.Delete(pending);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(backup,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
            return "Removed setup files were sent to the Recycle Bin.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return "Removal complete. Windows could not recycle all the files. Remaining files are in " + backup;
        }
    }
}
