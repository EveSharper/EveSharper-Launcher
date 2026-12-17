using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveSharper.Launcher;

// An install the released launcher made ("EveSharper world 1"): its world in a PostgreSQL database of its own in the
// folder (pgdata, player.store, login.dat), the client, the accounts and their saved passwords. The first start of this
// launcher on such a folder converts the launcher's own records in place: the folder, its name and the client stay where
// they are, nothing is copied or moved, and every old file is kept. The records the old launcher kept differently are
// written in this launcher's form (the first pilot's password, the world owner's password, the account list) and the
// old world's database is recorded last (earlier-world.json), so a conversion that cannot finish takes back what it
// wrote and leaves the old records as they were. The folder keeps the released launcher's marker, which ignores these
// files, so the released launcher still opens and hosts the world as before. Only once this launcher changes what the
// released launcher uses (Commit: the world moved and ready here, or a removal) is the folder marked as this launcher's;
// the released launcher then refuses it ("This installation uses an unknown world format."), so the two never host
// diverging copies of one world. The old launcher's container permissions on the client are taken back afterwards,
// after start-client's own kept grant (PlayerWorld.ReleaseOldContainer). The old world itself moves into the new world's
// database when the player first sets up hosting here (OldWorldMove); its old files stay until the player removes them,
// the old runtime in support-v1 too: this launcher runs its own runtime.
internal static class OldInstall
{
    internal const string Format = "EveSharper world 1", RecordFile = "earlier-world.json";
    // The old launcher's runtime and PostgreSQL. Its files may be hard links shared with other folders, which start-client
    // refuses in a folder it grants the client, so this launcher never runs anything from it.
    internal const string SupportFolder = "support-v1";
    const string StoreHeader = "EveSharper PostgreSQL store";

    // The old world's database, kept where it is: "portable" (pgdata in the folder) or "docker" (the old launcher's
    // own container), its database name from player.store and the port login.dat gave it.
    internal sealed record KeptDatabase(string Mode, string? Name, int? Port);
    // Moved: when the old world's database was copied into this folder's Compose world; null until then.
    internal sealed record Record(string Format, KeptDatabase? Database, string[] Accounts, DateTimeOffset? Moved = null);
    sealed record Keys(string Db, string Game, int Port);

    internal static bool Is(string root)
    {
        string marker = Path.Combine(root, SetupRemoval.MarkerFile);
        return File.Exists(marker) && File.ReadAllText(marker) == Format;
    }

    // Converted, still with the released launcher's marker: this launcher's to use, and the released launcher's still.
    internal static bool Converted(string root) => Is(root) && File.Exists(Path.Combine(root, RecordFile));

    // Marks a converted folder as this launcher's, at the first change the released launcher could not follow. From
    // here the released launcher refuses the folder as an unknown world format.
    internal static void Commit(string root)
    {
        if (Converted(root)) PlayerAssets.ReplaceClientFile(Path.Combine(root, SetupRemoval.MarkerFile), Encoding.ASCII.GetBytes(SetupRemoval.Marker));
    }

    // The converted install's record of the old world, or null for a folder this launcher made.
    internal static Record? Read(string root)
    {
        string path = Path.Combine(root, RecordFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<Record>(File.ReadAllBytes(path)) : null;
    }

    // The old world's database while it still has to move into the new world; null once moved or when there is none.
    internal static KeptDatabase? PendingMove(string root) => Read(root) is { Database: { } database, Moved: null } ? database : null;

    // Records the move as done: the commit point of OldWorldMove. A retry before it moves the world again.
    internal static void MarkMoved(string root, DateTimeOffset when) =>
        PlayerAssets.ReplaceClientFile(Path.Combine(root, RecordFile), JsonSerializer.SerializeToUtf8Bytes(Read(root)! with { Moved = when }));

    // The static cache the earlier launcher built for the client (cache\<version>\static.evescache; the newest one when it
    // kept several), for a converted install only; null when there is none.
    internal static string? StaticCache(string root)
    {
        string folder = Path.Combine(root, "cache");
        if (Read(root) == null || !Directory.Exists(folder)) return null;
        return Directory.EnumerateDirectories(folder).Select(version => new FileInfo(Path.Combine(version, "static.evescache")))
            .Where(file => file.Exists).OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }

    // The old world's database password, from login.dat.
    internal static string DatabasePassword(string root) =>
        JsonSerializer.Deserialize<Keys>(PlayerWorld.Unprotect(File.ReadAllBytes(Path.Combine(root, "login.dat"))))?.Db
        ?? throw new InvalidDataException("login.dat is empty.");

    // The id the earlier Sharper gave a world whose database ran in Docker; its container is evesharper-<id>.
    internal static Guid? DockerId(string root)
    {
        string record = Path.Combine(root, "postgres-world.json");
        if (!File.Exists(record)) return null;
        using var state = JsonDocument.Parse(File.ReadAllBytes(record));
        return state.RootElement.TryGetProperty("Id", out var id) && id.TryGetGuid(out var value) ? value : null;
    }

    sealed class NotConverted(string why, Exception? inner) :
        IOException("This folder holds an install from the earlier launcher that could not be converted, so its files are unchanged. " + why, inner);
    static NotConverted Refusal(string why, Exception? inner = null) => new(why, inner);

    // Read-only: refuses with the reason when the install cannot be converted.
    internal static void Check(string root) => Plan(root);

    // What the conversion writes, in order; reads only.
    static List<(string Path, byte[] Bytes)> Plan(string root)
    {
        if (SetupRemoval.PendingRemoval(root)) throw Refusal("Finish the interrupted removal with the earlier launcher first.");
        string login = Path.Combine(root, "login.dat"), store = Path.Combine(root, "player.store"), pgdata = Path.Combine(root, "pgdata");
        string databaseRecord = Path.Combine(root, "postgres-world.json");
        foreach (var path in new[] { login, store, databaseRecord, Path.Combine(root, "local-accounts.json"), Path.Combine(root, "owner.dat"), Path.Combine(root, RecordFile) })
            PlayerAssets.CheckClientPath(root, path);
        bool hasDatabase = File.Exists(store) || Directory.Exists(pgdata) || File.Exists(databaseRecord);
        if (!File.Exists(login) && hasDatabase) throw Refusal("Its world database has no connection details (login.dat). Restore login.dat, then start again.");

        Keys? keys = null;
        if (File.Exists(login))
        {
            try
            {
                keys = JsonSerializer.Deserialize<Keys>(PlayerWorld.Unprotect(File.ReadAllBytes(login)))
                    ?? throw new InvalidDataException("login.dat is empty.");
            }
            catch (Exception error) when (error is CryptographicException or JsonException or InvalidDataException or PlatformNotSupportedException)
            {
                throw Refusal("Its saved logins (login.dat) cannot be read by this Windows user. Start the launcher as the Windows user who installed it.", error);
            }
        }

        KeptDatabase? database = null;
        if (hasDatabase)
        {
            string mode;
            try { mode = SavedDatabaseMode(root) ?? "portable"; }
            catch (Exception error) when (error is JsonException or InvalidDataException) { throw Refusal("Its database settings (postgres-world.json) cannot be read.", error); }
            string[] lines = File.Exists(store) ? File.ReadAllLines(store) : [];
            database = new(mode, lines is [StoreHeader, var name, ..] ? name : null, keys?.Port);
        }

        // The account list: kept as it is; a first world from before the list showed its one account, pilot.
        string accountsPath = Path.Combine(root, "local-accounts.json");
        string[] accounts;
        bool writeAccounts = false;
        if (File.Exists(accountsPath))
        {
            try { accounts = JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(accountsPath)) ?? throw new JsonException("Empty account list."); }
            catch (JsonException error) { throw Refusal("Its account list (local-accounts.json) cannot be read.", error); }
        }
        else
        {
            bool wasReady = keys != null && File.Exists(store) && Directory.EnumerateFiles(root, "ready-*").Any();
            accounts = wasReady ? ["pilot"] : [];
            writeAccounts = wasReady;
        }

        var writes = new List<(string, byte[])>();
        if (writeAccounts) writes.Add((accountsPath, JsonSerializer.SerializeToUtf8Bytes(accounts)));
        if (keys != null)
        {
            // The world owner's identity was created with the game password once account-setup-v2 was written.
            string owner = Path.Combine(root, "owner.dat");
            if (File.Exists(Path.Combine(root, "account-setup-v2")) && !File.Exists(Path.Combine(root, "account-owner.pending")) && !File.Exists(owner))
                writes.Add((owner, PlayerWorld.Protect(keys.Game)));
            // Before account-setup-v2 the first account, pilot, logged in with the game password from login.dat.
            string pilot = PlayerWorld.PasswordFile(root, "pilot");
            if (!File.Exists(Path.Combine(root, "account-setup-v2")) && !File.Exists(pilot))
                writes.Add((pilot, PlayerWorld.Protect(keys.Game)));
        }
        // The record goes last: it is what makes the folder converted (Converted), so a start that stops before it converts again.
        if (!File.Exists(Path.Combine(root, RecordFile)))
            writes.Add((Path.Combine(root, RecordFile), JsonSerializer.SerializeToUtf8Bytes(new Record(Format, database, accounts))));
        return writes;
    }

    static string? SavedDatabaseMode(string root)
    {
        string record = Path.Combine(root, "postgres-world.json");
        if (!File.Exists(record)) return File.Exists(Path.Combine(root, "pgdata", "PG_VERSION")) ? "portable" : null;
        using var state = JsonDocument.Parse(File.ReadAllBytes(record));
        if (state.RootElement.TryGetProperty("Mode", out var mode) && mode.GetString() is "portable" or "docker") return mode.GetString();
        throw new InvalidDataException("Unknown database mode.");
    }

    // Converts the install once; false when the folder is not an old install or is converted already (a second start
    // converts nothing). The folder keeps the released launcher's marker until Commit.
    internal static bool Adopt(string root, IProgress<string>? progress = null)
    {
        root = Path.GetFullPath(root);
        if (!Is(root) || Converted(root)) return false;
        string lockPath = Path.Combine(root, "world.lock");
        bool lockExisted = File.Exists(lockPath);
        FileStream held;
        try { held = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw Refusal("Another launcher is using this folder. Close it, then start again.", error);
        }
        var written = new List<string>();
        var folders = new List<string>();
        try
        {
            using (held)
            {
                if (!Is(root) || Converted(root)) return false;
                try
                {
                    // The record, written last, completes the conversion: until it exists a start converts again from the old records.
                    foreach (var (path, bytes) in Plan(root))
                    {
                        string folder = Path.GetDirectoryName(path)!;
                        // Saved passwords (owner.dat, account-passwords) are this user's alone.
                        bool secret = Path.GetFileName(path) == "owner.dat" || Path.GetFileName(folder) == "account-passwords";
                        if (!Directory.Exists(folder))
                        {
                            if (secret) PrivateAccess.Folder(folder); else Directory.CreateDirectory(folder);
                            folders.Add(folder);
                        }
                        if (secret) PrivateAccess.ReplaceFile(path, bytes); else PlayerAssets.ReplaceClientFile(path, bytes);
                        written.Add(path);
                    }                }
                catch (Exception error)
                {
                    foreach (string path in Enumerable.Reverse(written)) File.Delete(path);
                    foreach (string folder in Enumerable.Reverse(folders))
                        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                    if (error is NotConverted) throw;
                    throw Refusal(error.Message, error);
                }
            }
        }
        finally
        {
            if (!lockExisted && !SetupRemoval.Claimed(root)) File.Delete(lockPath);
        }
        progress?.Report("Converted this install from the earlier launcher. Its accounts and client stay where they are, and its world moves into the new world when you host here.");
        return true;
    }
}
