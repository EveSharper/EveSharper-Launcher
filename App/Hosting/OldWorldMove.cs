using System.IO;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// Moves the world of an install the earlier launcher made into this folder's Compose world, before Sharper first starts
// on it: every account, character, asset and setting its database held. The old server runs from its own programs, as
// the earlier launcher ran it (its PostgreSQL programs on this PC, or its own Docker container), only to be read: its
// database is copied out with pg_dump and restored into the new world's database with pg_restore, both run from the
// PostgreSQL image Sharper's compose.yaml already uses, so nothing new is downloaded. Sharper's prepare-store then
// opens the moved store and brings its schema forward with Sharper's own migrations. The old files stay where they
// are. A move that fails takes the new world's copy back, leaves the new world empty and the old one as it was, and
// says why; the next setup tries again.
internal sealed class OldWorldMove(ICommandRunner commands, string docker, string root, ComposeStack stack, SharperEnv env, IProgress<string> progress)
{
    internal const string StagingFolder = "world-move", DumpFile = "old-world.dump";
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

    string Staging => Path.Combine(root, StagingFolder);
    string Store => Path.Combine(stack.World, "player.store");
    string Image => stack.DatabaseImage();

    // A one-off container of the database image: no pull, the password only through the environment.
    Command Postgres(string[] network, string? password, bool mount, bool readOnly, params string[] arguments)
    {
        string[] passwordArguments = password != null ? ["-e", "PGPASSWORD"] : [];
        string[] mountArguments = mount ? ["--mount", $"type=bind,source={Staging},target=/move" + (readOnly ? ",readonly" : "")] : [];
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
    internal Command Restore(OldServer old) => Postgres(["--network", ComposeStack.Network(env)], SharperEnv.DatabasePassword(stack.World), true, true,
        "pg_restore", "-h", "db", "-U", User, "-d", old.Database, "--no-owner", "--no-acl", "--exit-on-error", "--single-transaction", DumpInContainer);

    internal static Command PortableStatus(OldServer old) => new(old.PgCtl!, ["status", "-D", old.DataFolder!]);
    // As the earlier launcher started it: listening on loopback only, at the world's port, its log in the folder.
    internal Command PortableStart(OldServer old) => new(old.PgCtl!, ["start", "-w", "-t", "600", "-D", old.DataFolder!, "-l", Path.Combine(root, "postgres.log"),
        "-o", $"-h 127.0.0.1 -p {old.Port} -c max_connections=300"]) { OutputUnread = true };
    internal static Command PortableStop(OldServer old) => new(old.PgCtl!, ["stop", "-m", "fast", "-w", "-D", old.DataFolder!]);
    internal Command ContainerRunning(OldServer old) => new(docker, ["container", "inspect", "-f", "{{.State.Running}}", old.Container!]);
    internal Command ContainerStart(OldServer old) => new(docker, ["start", old.Container!]);
    internal Command ContainerStop(OldServer old) => new(docker, ["stop", old.Container!]);

    // Starts the old server unless it already runs; true when this move started it (and so stops it again).
    async Task<bool> StartOld(OldServer old, CancellationToken token)
    {
        if (old.Container != null)
        {
            var running = await commands.Run(ContainerRunning(old), token);
            if (running.ExitCode != 0) throw new NotMoved($"The old world's Docker container {old.Container} is missing. {running.Tail}".Trim());
            if (running.Output.Trim() == "true") return false;
            await commands.Checked(ContainerStart(old), "Starting the old world's database container", token);
            return true;
        }
        var status = await commands.Run(PortableStatus(old), token);
        if (status.ExitCode == 0) return false;
        if (status.ExitCode != 3) throw new NotMoved($"The old world's PostgreSQL could not be inspected (pg_ctl status exit {status.ExitCode}). {status.Tail}".Trim());
        var start = await commands.Run(PortableStart(old), token);
        if (start.ExitCode != 0) throw new NotMoved("The old world's PostgreSQL did not start. See " + Path.Combine(root, "postgres.log"));
        return true;
    }

    Task<CommandResult> StopOld(OldServer old) => commands.Run(old.Container != null ? ContainerStop(old) : PortableStop(old), CancellationToken.None);

    static int Major(string pgDumpVersion) => Regex.Match(pgDumpVersion, @"\(PostgreSQL\) (\d+)") is { Success: true } match
        ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
        : throw new NotMoved("Sharper's database image did not report its pg_dump version. " + pgDumpVersion);

    internal async Task Run(OldServer old, CancellationToken token)
    {
        if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
        Directory.CreateDirectory(Staging);
        bool restoring = false;
        var copied = new List<string>();
        try
        {
            progress.Report("Starting the new world's database…");
            await commands.Checked(stack.StartDatabase(env), "Starting the new world's database", token);
            int imageMajor = Major(await commands.Checked(ImageVersion(), "Reading the pg_dump version in Sharper's database image", token));
            progress.Report("Starting the old world's database to copy it…");
            bool started = await StartOld(old, token);
            try
            {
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
                    var stopped = await StopOld(old);
                    if (stopped.ExitCode != 0) progress.Report("The old world's database did not stop: " + stopped.Tail);
                }
            }

            // Nothing of the new world names the old database until the move commits, so what a stopped move left is replaced.
            progress.Report("Restoring the old world into the new world's database…");
            restoring = true;
            File.Delete(Store);
            await commands.Checked(NewSql($"DROP DATABASE IF EXISTS {old.Database} WITH (FORCE)", $"CREATE DATABASE {old.Database}"),
                "Creating the world's database", token);
            await commands.Checked(Restore(old), "Restoring the old world (pg_restore)", token);
            await commands.Checked(NewSql($"COMMENT ON DATABASE {old.Database} IS '{ComposeStack.StoreInContainer}'"), "Naming the world's database", token);
            foreach (string suffix in StoreFolders)
            {
                string from = Path.Combine(root, "player.store" + suffix), to = Store + suffix;
                if (!Directory.Exists(from)) continue;
                if (Directory.Exists(to)) Directory.Delete(to, true);
                copied.Add(to);
                CopyFolder(from, to);
            }
            File.Copy(Path.Combine(root, "player.store"), Store);

            // Sharper opens the moved store and applies its newer migrations. A store from before Sharper squashed its
            // migrations is first moved onto the baseline with Sharper's own rebase-migrations.
            progress.Report("Bringing the old world up to this Sharper…");
            var prepared = await commands.Run(stack.PrepareStore(env), token);
            if (prepared.ExitCode != 0 && prepared.Output.Contains("rebase-migrations", StringComparison.Ordinal))
            {
                await commands.Checked(stack.RebaseStore(env), "Sharper's rebase-migrations", token);
                prepared = await commands.Run(stack.PrepareStore(env), token);
            }
            if (prepared.ExitCode != 0) throw new IOException($"Sharper's prepare-store refused the old world (exit {prepared.ExitCode}). {prepared.Tail}".Trim());
            OldInstall.MarkMoved(root, DateTimeOffset.UtcNow);
        }
        catch (Exception error)
        {
            if (restoring)
            {
                File.Delete(Store);
                foreach (string folder in copied) if (Directory.Exists(folder)) Directory.Delete(folder, true);
                var dropped = await commands.Run(NewSql($"DROP DATABASE IF EXISTS {old.Database} WITH (FORCE)"), CancellationToken.None);
                if (dropped.ExitCode != 0) progress.Report("The new world's partial copy could not be removed now; the next try replaces it. " + dropped.Tail);
            }
            if (error is OperationCanceledException) throw;
            throw new NotMoved("The old world was not moved, so the new world stays empty and the old world is unchanged in " + root + ". " + error.Message, error);
        }
        finally
        {
            if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
        }
        progress.Report("Moved the old world into the new world. Its old files stay in " + root +
            (old.Container != null ? $", and its Docker container {old.Container} with its data volume," : "") + " until you remove them.");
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
