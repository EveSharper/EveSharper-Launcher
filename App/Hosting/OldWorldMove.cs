using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// Moves the world of an install the earlier launcher made into this folder's Compose world, before Sharper first starts
// on it: every account, character, asset and setting its database held. The old server runs from its own programs, as
// the earlier launcher ran it (its PostgreSQL programs on this PC, or its own Docker container), only to be read: its
// database is copied out with pg_dump and restored into a new database of the new world with pg_restore, both run from
// the PostgreSQL image Sharper's compose.yaml already uses, so nothing new is downloaded. Sharper's prepare-store then
// opens the moved store and brings its schema forward with Sharper's own migrations. The old files stay where they are.
// The move deletes only what it made itself: its staging folder, database, store file and copied folders are each
// written to its journal (world-move.json) before they are made; a store or folder already in the new world is refused,
// never replaced; and a move that fails or is stopped takes back exactly what its journal names, now or on the next try.
// The move is committed (Commit) only once the new world is ready; until then the old world is still to move.
internal sealed class OldWorldMove(ICommandRunner commands, string docker, string root, ComposeStack stack, SharperEnv env, IProgress<string> progress)
{
    internal const string StagingFolder = "world-move", DumpFile = "old-world.dump", JournalFile = "world-move.json";
    const string DumpInContainer = "/move/" + DumpFile, User = "evesharper";
    // The folders Sharper keeps beside a store file: the players' portraits and map tags.
    internal static readonly string[] StoreFolders = [".portraits", ".maptags"];
    static readonly Regex DatabaseName = new(@"^es_[A-Za-z0-9]{1,60}\z");

    // The old world's server: Mode "portable" runs PgCtl on DataFolder at Port; "docker" starts Container.
    internal sealed record OldServer(string Mode, string Database, int Port, string Password, string? PgCtl, string? DataFolder, string? Container)
    {
        // How a one-off container of the image reaches the old server, and the host and port it names.
        internal string[] Network => Container != null ? ["--network", "container:" + Container] : ["--add-host", "host.docker.internal:host-gateway"];
        internal string Host => Container != null ? "127.0.0.1" : "host.docker.internal";
        internal string ServerPort => (Container != null ? 5432 : Port).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal sealed class NotMoved(string why, Exception? inner = null) : IOException(why, inner);

    // What a move made, each recorded before it is made: its staging folder, the new world's database, the new world's
    // store file and the folders copied beside it.
    internal sealed record Journal(string? Staging, string? Database = null, bool Store = false, string[]? Folders = null);

    // Finds the old world's server from the converted install's records; refuses with the reason when it cannot run.
    // programs: where the earlier Sharper unpacked its PostgreSQL for a world (%LOCALAPPDATA%\EveSharper\PostgreSQL).
    internal static OldServer Locate(string root, OldInstall.KeptDatabase kept, string programs)
    {
        if (kept.Name is not { } name || !DatabaseName.IsMatch(name))
            throw new NotMoved("The old world's player.store does not name a database Sharper can open.");
        if (kept.Port is not { } port) throw new NotMoved("The old world's login.dat has no database port.");
        string password = OldInstall.DatabasePassword(root);
        if (kept.Mode == "docker")
            return new("docker", name, port, password, null, null,
                "evesharper-" + (OldInstall.DockerId(root) ?? throw new NotMoved("The old world's postgres-world.json does not name its Docker container.")).ToString("N"));
        string data = Path.Combine(root, "pgdata"), versionFile = Path.Combine(data, "PG_VERSION");
        if (!File.Exists(versionFile)) throw new NotMoved("The old world's database folder (pgdata) is missing its PG_VERSION.");
        string major = File.ReadAllText(versionFile).Trim();
        // Worlds from before Sharper ran the database kept the launcher's PostgreSQL in support-v1; later ones used the
        // copy Sharper unpacked per version, named like 17.12.0-win-x64.
        string bundled = Path.Combine(root, OldInstall.SupportFolder, "postgres", "bin", "pg_ctl.exe");
        string? pgCtl = File.Exists(bundled) ? bundled : Directory.Exists(programs)
            ? Directory.EnumerateDirectories(programs, major + ".*-win-x64")
                .Select(folder => Path.Combine(folder, "bin", "pg_ctl.exe")).Where(File.Exists)
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)))![..^"-win-x64".Length], out var v) ? v : new Version())
                .FirstOrDefault()
            : null;
        if (pgCtl == null)
            throw new NotMoved($"The PostgreSQL {major} programs that ran the old world are gone (support-v1\\postgres here, or {programs}). Reinstall the earlier launcher's world programs, then try again.");
        return new("portable", name, port, password, pgCtl, data, null);
    }

    internal static string Programs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "PostgreSQL");

    internal static Journal? ReadJournal(string root)
    {
        string path = Path.Combine(root, JournalFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path)) : null;
    }

    string JournalPath => Path.Combine(root, JournalFile);
    string Store => Path.Combine(stack.World, "player.store");
    string Image => stack.DatabaseImage();
    // This move's own staging folder: a new name for every try, so no folder already there is ever reused or replaced.
    readonly string staging = Path.Combine(root, StagingFolder + "-" + Guid.NewGuid().ToString("N"));
    Journal journal = new(null);

    void Record(Journal next)
    {
        PlayerAssets.ReplaceClientFile(JournalPath, JsonSerializer.SerializeToUtf8Bytes(next));
        journal = next;
    }

    // A one-off container of the database image: no pull, the password only through the environment.
    Command Postgres(string[] network, string? password, bool mount, bool readOnly, params string[] arguments)
    {
        string[] passwordArguments = password != null ? ["-e", "PGPASSWORD"] : [];
        string[] mountArguments = mount ? ["--mount", $"type=bind,source={staging},target=/move" + (readOnly ? ",readonly" : "")] : [];
        var command = new Command(docker, ["run", "--rm", "--pull", "never", .. network, .. passwordArguments, .. mountArguments, Image, .. arguments]);
        return password == null ? command : command with { Environment = new Dictionary<string, string?> { ["PGPASSWORD"] = password } };
    }

    internal Command ImageVersion() => Postgres([], null, false, false, "pg_dump", "--version");
    internal Command OldReady(OldServer old) => Postgres(old.Network, null, false, false, "pg_isready", "-h", old.Host, "-p", old.ServerPort, "-t", "120");
    internal Command OldVersion(OldServer old) => Postgres(old.Network, old.Password, false, false,
        "psql", "-h", old.Host, "-p", old.ServerPort, "-U", User, "-d", old.Database, "-tA", "-c", "SHOW server_version_num");
    internal Command Dump(OldServer old) => Postgres(old.Network, old.Password, true, false,
        "pg_dump", "-h", old.Host, "-p", old.ServerPort, "-U", User, "-d", old.Database, "-Fc", "-f", DumpInContainer);
    internal Command NewSql(params string[] statements) => Postgres(["--network", ComposeStack.Network(env)], SharperEnv.DatabasePassword(stack.World), false, false,
        ["psql", "-h", "db", "-U", User, "-d", "postgres", "-v", "ON_ERROR_STOP=1", .. statements.SelectMany(sql => new[] { "-c", sql })]);
    internal Command Restore(string database) => Postgres(["--network", ComposeStack.Network(env)], SharperEnv.DatabasePassword(stack.World), true, true,
        "pg_restore", "-h", "db", "-U", User, "-d", database, "--no-owner", "--no-acl", "--exit-on-error", "--single-transaction", DumpInContainer);

    internal static Command PortableStatus(OldServer old) => new(old.PgCtl!, ["status", "-D", old.DataFolder!]);
    // As the earlier launcher started it: listening on loopback only, at the world's port, its log in the folder.
    internal Command PortableStart(OldServer old) => new(old.PgCtl!, ["start", "-w", "-t", "600", "-D", old.DataFolder!, "-l", Path.Combine(root, "postgres.log"),
        "-o", $"-h 127.0.0.1 -p {old.Port} -c max_connections=300"]) { OutputUnread = true };
    internal static Command PortableStop(OldServer old) => new(old.PgCtl!, ["stop", "-m", "fast", "-w", "-D", old.DataFolder!]);
    internal Command ContainerRunning(OldServer old) => new(docker, ["container", "inspect", "-f", "{{.State.Running}}", old.Container!]);
    internal Command ContainerStart(OldServer old) => new(docker, ["start", old.Container!]);
    internal Command ContainerStop(OldServer old) => new(docker, ["stop", old.Container!]);

    // True when the old server is stopped, so this move starts it and stops it again; reads only.
    async Task<bool> OldStopped(OldServer old, CancellationToken token)
    {
        if (old.Container != null)
        {
            var running = await commands.Run(ContainerRunning(old), token);
            if (running.ExitCode != 0) throw new NotMoved($"The old world's Docker container {old.Container} is missing. {running.Explained}".Trim());
            return running.Output.Trim() != "true";
        }
        var status = await commands.Run(PortableStatus(old), token);
        if (status.ExitCode == 0) return false;
        if (status.ExitCode != 3) throw new NotMoved($"The old world's PostgreSQL could not be inspected (pg_ctl status exit {status.ExitCode}). {status.Explained}".Trim());
        return true;
    }

    async Task StartOld(OldServer old, CancellationToken token)
    {
        if (old.Container != null) { await commands.Checked(ContainerStart(old), "Starting the old world's database container", token); return; }
        var start = await commands.Run(PortableStart(old), token);
        if (start.ExitCode != 0) throw new NotMoved("The old world's PostgreSQL did not start. See " + Path.Combine(root, "postgres.log"));
    }

    Task<CommandResult> StopOld(OldServer old) => commands.Run(old.Container != null ? ContainerStop(old) : PortableStop(old), CancellationToken.None);

    static int Major(string pgDumpVersion) => Regex.Match(pgDumpVersion, @"\(PostgreSQL\) (\d+)") is { Success: true } match
        ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
        : throw new NotMoved("Sharper's database image did not report its pg_dump version. " + pgDumpVersion);

    // Copies the old world into a new database of the new world and has Sharper's prepare-store open it. A move that
    // fails or is stopped takes back what it made, and says whether all of it went. On success the new world holds the
    // old one, uncommitted: Commit records it once the world is ready, RollBack takes it back if the setup fails after.
    internal async Task Run(OldServer old, CancellationToken token)
    {
        try
        {
            progress.Report("Starting the new world's database…");
            await commands.Checked(stack.StartDatabase(env), "Starting the new world's database", token);
            // What an earlier try made and could not take back goes first; nothing the move did not make is touched.
            if (ReadJournal(root) is { } earlier)
            {
                journal = earlier;
                if (!await TakeBack())
                    throw new NotMoved("What an earlier try of the move made could not all be removed, so nothing was copied this time. " + Leftovers);
            }
            Record(new(staging));
            // The dump holds the whole world, passwords included: only this user can open the folder it is written to.
            PrivateAccess.Folder(staging);
            oldContainer = old.Container;
            await Copy(old, token);
            // The dump is not needed once restored.
            Directory.Delete(staging, true);
            Record(journal with { Staging = null });
        }
        catch (Exception error)
        {
            bool clean = await TakeBack();
            if (error is OperationCanceledException && clean) throw;
            throw Failure(error, clean);
        }
    }

    string? oldContainer;

    async Task Copy(OldServer old, CancellationToken token)
    {
        int imageMajor = Major(await commands.Checked(ImageVersion(), "Reading the pg_dump version in Sharper's database image", token));
        progress.Report("Starting the old world's database to copy it…");
        // Ownership is settled before the start: a move stopped while the old server starts still stops it.
        bool started = await OldStopped(old, token);
        try
        {
            if (started) await StartOld(old, token);
            await commands.Checked(OldReady(old), "Waiting for the old world's database", token);
            string number = (await commands.Checked(OldVersion(old), "Reading the old world's PostgreSQL version", token)).Trim();
            if (!int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int serverVersion))
                throw new NotMoved("The old world's database did not report its version. " + number);
            if (serverVersion / 10000 > imageMajor)
                throw new NotMoved($"The old world's database is PostgreSQL {serverVersion / 10000}, newer than PostgreSQL {imageMajor} in Sharper's database image " +
                    $"({Image}), so its copy could not be restored there.");
            progress.Report("Copying the old world out of its database…");
            await commands.Checked(Dump(old), "Copying the old world (pg_dump)", token);
        }
        finally
        {
            if (started)
            {
                // A server already gone (pg_ctl status: not running) needs no stop, so pg_ctl's "PID file does not exist" is not news.
                var stopped = await StopOld(old);
                if (stopped.ExitCode != 0 && !(old.Container == null && (await commands.Run(PortableStatus(old), CancellationToken.None)).ExitCode == 3))
                    progress.Report("The old world's database did not stop. " + stopped.Explained);
            }
        }

        // The new world's store and the folders beside it are this move's to make; one already there is kept and refused.
        string[] lines = File.ReadAllLines(Path.Combine(root, "player.store"));
        var folders = StoreFolders.Select(suffix => (From: Path.Combine(root, "player.store" + suffix), To: Store + suffix))
            .Where(pair => Directory.Exists(pair.From)).ToArray();
        foreach (string existing in folders.Select(pair => pair.To).Prepend(Store))
            if (File.Exists(existing) || Directory.Exists(existing))
                throw new NotMoved($"The new world already holds {existing}, which this move did not make, so it was kept and nothing was restored. " +
                    "Move it out of the world folder, then set up hosting again.");

        progress.Report("Restoring the old world into the new world's database…");
        string database = "es_" + Guid.NewGuid().ToString("N");
        Record(journal with { Database = database });
        await commands.Checked(NewSql($"CREATE DATABASE {database}"), "Creating the world's database", token);
        await commands.Checked(Restore(database), "Restoring the old world (pg_restore)", token);
        await commands.Checked(NewSql($"COMMENT ON DATABASE {database} IS '{ComposeStack.StoreInContainer}'"), "Naming the world's database", token);
        foreach (var (from, to) in folders)
        {
            Record(journal with { Folders = [.. journal.Folders ?? [], to] });
            CopyFolder(from, to);
        }
        // The store names the new database; every other line of the old store stays as it was.
        Record(journal with { Store = true });
        using (var output = new StreamWriter(new FileStream(Store, FileMode.CreateNew, FileAccess.Write), new System.Text.UTF8Encoding(false)))
            output.Write(string.Join("\n", lines.Select((line, at) => at == 1 ? database : line)) + "\n");

        // Sharper opens the moved store and applies its newer migrations. A store from before Sharper squashed its
        // migrations is first moved onto the baseline with Sharper's own rebase-migrations.
        progress.Report("Bringing the old world up to this Sharper…");
        var prepared = await commands.Run(stack.PrepareStore(env), token);
        if (prepared.ExitCode != 0 && prepared.Output.Contains("rebase-migrations", StringComparison.Ordinal))
        {
            await commands.Checked(stack.RebaseStore(env), "Sharper's rebase-migrations", token);
            prepared = await commands.Run(stack.PrepareStore(env), token);
        }
        if (prepared.ExitCode != 0) throw new IOException($"Sharper's prepare-store refused the old world (exit {prepared.ExitCode}). {prepared.Explained}".Trim());
    }

    // Takes back what the journal names, newest first. True once all of it is gone, and the journal with it; otherwise
    // the journal keeps only what is left, for the next try.
    async Task<bool> TakeBack()
    {
        static bool Deleted(Action delete)
        {
            try { delete(); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
        var left = journal;
        if (left.Store && Deleted(() => File.Delete(Store))) left = left with { Store = false };
        if (left.Folders is { } folders)
            left = left with { Folders = folders.Where(folder => !Deleted(() => { if (Directory.Exists(folder)) Directory.Delete(folder, true); })).ToArray() };
        if (left.Database is { } database)
        {
            var dropped = DatabaseName.IsMatch(database) ? await commands.Run(NewSql($"DROP DATABASE IF EXISTS {database} WITH (FORCE)"), CancellationToken.None) : null;
            if (dropped is { ExitCode: 0 }) left = left with { Database = null };
            else progress.Report("The new world's partial copy could not be removed now. " + dropped?.Explained);
        }
        // Only a staging folder of the move's own naming, directly in the install folder.
        if (left.Staging is { } staged && Path.GetFileName(staged).StartsWith(StagingFolder + "-", StringComparison.Ordinal) &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(staged)), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) &&
            Deleted(() => { if (Directory.Exists(staged)) Directory.Delete(staged, true); }))
            left = left with { Staging = null };
        if (left is { Store: false, Database: null, Staging: null } && (left.Folders ?? []).Length == 0)
        {
            File.Delete(JournalPath);
            journal = new(null);
            return true;
        }
        Record(left);
        return false;
    }

    string Leftovers => "The next try removes them first: " +
        string.Join(", ", new[] { journal.Store ? Store : null, journal.Database, journal.Staging }.Concat(journal.Folders ?? []).OfType<string>()) + ".";

    Exception Failure(Exception error, bool clean) => error is NotMoved && clean ? error : new NotMoved(clean
        ? "The old world was not moved, so the new world stays empty and the old world is unchanged in " + root + ". " + error.Message
        : "The old world was not moved and is unchanged in " + root + ", but the new world still holds part of its copy. " + Leftovers + " " + error.Message, error);

    // Takes back a move Run finished when the world setup after it fails; the error to raise says whether all of it is
    // gone (a stopped setup whose copy is all gone stays the cancellation it was).
    internal async Task<Exception> RollBack(Exception error)
    {
        bool clean = await TakeBack();
        return error is OperationCanceledException && clean ? error : Failure(error, clean);
    }

    // The commit point, once the new world is ready: the move is recorded, then its journal goes, so nothing it made is
    // ever taken back.
    internal void Commit()
    {
        OldInstall.MarkMoved(root, DateTimeOffset.UtcNow);
        File.Delete(JournalPath);
        progress.Report("Moved the old world into the new world. Its old files stay in " + root +
            (oldContainer != null ? $", and its Docker container {oldContainer} with its data volume," : "") + " until you remove them.");
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }
}
