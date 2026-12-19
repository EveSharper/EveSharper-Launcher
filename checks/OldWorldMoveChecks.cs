using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;
using static HostingChecks;

// Hosting in a folder the earlier launcher made moves its world into the new Compose world before Sharper first starts:
// the old server runs from its own programs only to be copied, the copy is made and restored with the PostgreSQL in the
// image Sharper's compose.yaml uses, into a new database of the new world, a database newer than that image is refused,
// the move deletes only what it made (a folder, store or database already there is kept), a failed or stopped move takes
// back what it made and leaves the old world as it was, the move is committed only once the world is ready, and a retry
// moves it.
[SupportedOSPlatform("windows")]
internal static class OldWorldMoveChecks
{
    const string Image = "postgres:17", Project = "sharper-world-abc123";
    static readonly string OldPassword = Convert.ToHexString(new byte[24]);

    static void Check(bool ok, string purpose) { if (!ok) throw new Exception(purpose); }
    static bool Is(Command command, params string[] start) => command.Arguments.Take(start.Length).SequenceEqual(start);
    // The program a one-off database container runs, with its arguments.
    static string Tool(Command command) => command.Arguments is ["run", ..] && command.Arguments.ToList().IndexOf(Image) is int at and >= 0
        ? string.Join(' ', command.Arguments.Skip(at + 1)) : "";
    static bool PgCtl(Command command, string verb) => command.File.EndsWith("pg_ctl.exe", StringComparison.OrdinalIgnoreCase) && command.Arguments[0] == verb;
    // The host folder a copy step mounts on /move: the move's own staging folder.
    static string Staging(Command command) => command.Arguments.Single(a => a.StartsWith("type=bind,source=", StringComparison.Ordinal))
        ["type=bind,source=".Length..].Split(",target=")[0];
    // The database the move restored into, from its pg_restore.
    static string Restored(FakeRunner runner) => runner.Ran.Select(Tool).Single(t => t.StartsWith("pg_restore", StringComparison.Ordinal)).Split(' ')[6];
    static bool Ran(FakeRunner runner, string sql) => runner.Ran.Any(c => Tool(c).Contains(sql, StringComparison.Ordinal));
    // Nothing of a move is left: no staging folder of its own, no journal.
    static bool NoMoveLeft(string install) => !Directory.EnumerateDirectories(install, OldWorldMove.StagingFolder + "-*").Any() &&
        !File.Exists(Path.Combine(install, OldWorldMove.JournalFile));

    sealed record Replies(string ServerVersion = "170012", bool FailRestore = false, bool SquashedHistory = false, bool OldRunning = false,
        bool FailDrop = false, bool CancelStart = false, bool FailOwner = false, bool StopFails = false, bool GoneBeforeStop = false);

    // pg_ctl as the old world's PostgreSQL answers it: status follows start and stop; a stop can fail with the server still
    // running, or find it already gone (pg_ctl's "PID file does not exist").
    static FakeRunner Runner(string install, Replies replies, Func<Command, CommandResult?>? first = null)
    {
        bool rebased = false, running = replies.OldRunning;
        return new(command =>
        {
            if (first?.Invoke(command) is { } answer) return answer;
            if (Is(command, "version")) return new(0, "27.3.1");
            if (Is(command, "compose", "version")) return new(0, "2.29.7");
            if (Is(command, "info")) return new(0, "27.3.1");
            if (Is(command, "compose") && command.Arguments.Contains("ps")) return new(0, "");
            if (Is(command, "compose") && command.Arguments.Contains("rebase-migrations")) { rebased = true; return new(0, "rebased"); }
            if (Is(command, "compose") && command.Arguments.Contains("prepare-store") && replies.SquashedHistory && !rebased)
                return new(1, "The database has the migration history from before the migrations were squashed into one baseline. Move it onto the baseline with EveSharper.Tools rebase-migrations <store-file>.");
            if (Is(command, "compose") && command.Arguments.Contains("create-identity") && replies.FailOwner) return new(1, "The identity store could not be reached.");
            if (PgCtl(command, "status")) return new(running ? 0 : 3, "");
            if (PgCtl(command, "start") && replies.CancelStart) throw new OperationCanceledException();
            if (PgCtl(command, "start")) { running = true; return new(0, "server started"); }
            if (PgCtl(command, "stop"))
            {
                if (replies.StopFails) return new(1, "pg_ctl: server does not shut down");
                running = false;
                return replies.GoneBeforeStop ? new(1, "pg_ctl: PID file \"C:\\old\\pgdata\\postmaster.pid\" does not exist\nIs server running?") : new(0, "server stopped");
            }
            string tool = Tool(command);
            if (tool == "pg_dump --version") return new(0, "pg_dump (PostgreSQL) 17.7 (Debian 17.7-3.pgdg13+1)");
            if (tool.EndsWith("SHOW server_version_num", StringComparison.Ordinal)) return new(0, replies.ServerVersion + "\n");
            if (tool.StartsWith("pg_dump ", StringComparison.Ordinal))
            {
                File.WriteAllBytes(Path.Combine(Staging(command), OldWorldMove.DumpFile), [80, 71, 68, 77, 80]);
                return new(0, "");
            }
            if (tool.StartsWith("pg_restore ", StringComparison.Ordinal) && replies.FailRestore) return new(1, "pg_restore: error: could not execute query");
            if (tool.Contains("DROP DATABASE", StringComparison.Ordinal) && replies.FailDrop) return new(1, "psql: error: database is being accessed");
            return new(0, "ok");
        });
    }

    // A converted install of the earlier launcher, with a world, its player portraits, the fetched source and a static cache.
    static (string Install, string Source) Fixture(string root)
    {
        string install = OldInstallChecks.OldWorld(Path.Combine(root, "install"), ownerIdentity: true, accountList: true);
        Directory.CreateDirectory(Path.Combine(install, "player.store.portraits"));
        File.WriteAllBytes(Path.Combine(install, "player.store.portraits", "90000001_256.jpg"), [1, 2]);
        Check(new PlayerWorld(install, new Progress<string>()).AdoptOldInstall(), "Fixture: the old install is converted.");
        string source = Path.Combine(root, "source");
        foreach (var file in new[] { "compose.local.yaml", "compose.remote.yaml", "Dockerfile", "src/EveSharper.Tools/EveSharper.Tools.csproj" })
        { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, file))!); File.WriteAllText(Path.Combine(source, file), ""); }
        File.WriteAllText(Path.Combine(source, "compose.yaml"), """
            services:
              db:
                image: postgres:17
                volumes:
                  - db:/var/lib/postgresql/data
              sharper:
                build: .
                image: evesharper/sharper:local
            volumes:
              db:
            """.Replace("\r\n", "\n"));
        WriteEnv(Path.Combine(install, "world"), "local", Project);
        File.WriteAllBytes(Path.Combine(install, "world", "static.evescache"), [7]);
        return (install, source);
    }

    static PlayerWorld World(string install, string source, FakeRunner runner)
    {
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, new DockerEngine(runner, _ => false, (_, _) => Task.CompletedTask, new Progress<string>()));
        world.SetSource(SharperSource.Local(source));
        return world;
    }

    static async Task<Exception?> Setup(PlayerWorld world)
    {
        try { await world.SetupWorld(WorldMode.Local("127.0.0.3"), default); return null; }
        catch (Exception error) { return error; }
    }

    // Every file the old world kept, unchanged; only the converted record, the marker (checked on its own) and this
    // launcher's own folders may differ.
    static bool OldFilesKept(Dictionary<string, byte[]> before, string install) =>
        before.Where(pair => !pair.Key.Equals(OldInstall.RecordFile, StringComparison.OrdinalIgnoreCase) &&
            !pair.Key.Equals(SetupRemoval.MarkerFile, StringComparison.OrdinalIgnoreCase) && !pair.Key.StartsWith("world" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .All(pair => File.Exists(Path.Combine(install, pair.Key)) && File.ReadAllBytes(Path.Combine(install, pair.Key)).AsSpan().SequenceEqual(pair.Value));

    internal static async Task Run(string testRoot)
    {
        await Plan(Path.Combine(testRoot, "move-plan"));
        await FailureAndRetry(Path.Combine(testRoot, "move-retry"));
        await Stopped(Path.Combine(testRoot, "move-stopped"));
        await OwnerFails(Path.Combine(testRoot, "move-owner"));
        await NewerRefused(Path.Combine(testRoot, "move-newer"));
        await SquashedHistory(Path.Combine(testRoot, "move-squashed"));
        await DockerWorld(Path.Combine(testRoot, "move-docker"));
        await EarlierCache(Path.Combine(testRoot, "move-cache"));
        await StopMessages(Path.Combine(testRoot, "move-stop"));
        Programs(Path.Combine(testRoot, "move-programs"));
        Console.WriteLine("Passed old-world move checks.");
    }

    // Stopping the old server it started: a server already gone is no news, one that did not stop is named.
    static async Task StopMessages(string root)
    {
        async Task<List<string>> Said(string name, Replies replies)
        {
            var (install, source) = Fixture(Path.Combine(root, name));
            var runner = Runner(install, replies);
            var said = new List<string>();
            var world = new PlayerWorld(install, new SyncProgress(said), null, runner, new DockerEngine(runner, _ => false, (_, _) => Task.CompletedTask, new Progress<string>()));
            world.SetSource(SharperSource.Local(source));
            Check(await Setup(world) is null && runner.Ran.Any(c => PgCtl(c, "stop")), $"Fixture: the move ({name}) runs and stops the old server.");
            return said;
        }
        var gone = await Said("gone", new(GoneBeforeStop: true));
        Check(!gone.Any(line => line.Contains("did not stop", StringComparison.Ordinal) || line.Contains("PID file", StringComparison.Ordinal)),
            "An old server already gone when the move stops it says nothing about its PID file: " + string.Join(" | ", gone));
        var stuck = await Said("stuck", new(StopFails: true));
        Check(stuck.Any(line => line.StartsWith("The old world's database did not stop. pg_ctl: server does not shut down. Details are in ", StringComparison.Ordinal)),
            "An old server that did not stop is named: " + string.Join(" | ", stuck));
    }

    // A converted install whose world has no static cache yet: world setup copies in the newest one the earlier launcher
    // built (cache import, done for the player) and keeps the old ones; with none there it still asks for one.
    static async Task EarlierCache(string root)
    {
        var (install, source) = Fixture(root);
        File.Delete(Path.Combine(install, "world", "static.evescache"));
        string older = Path.Combine(install, "cache", "0.1.3", "static.evescache"), newer = Path.Combine(install, "cache", "3724492.1", "static.evescache");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-2));
        Directory.CreateDirectory(Path.GetDirectoryName(newer)!);
        File.WriteAllBytes(newer, [5, 5, 5]);
        Check(await Setup(World(install, source, Runner(install, new()))) is null, "World setup in a converted folder without a static cache uses the earlier launcher's.");
        Check(File.ReadAllBytes(Path.Combine(install, "world", "static.evescache")).SequenceEqual(new byte[] { 5, 5, 5 }) &&
            File.ReadAllBytes(older).SequenceEqual(new byte[] { 9, 8, 7 }) && File.ReadAllBytes(newer).SequenceEqual(new byte[] { 5, 5, 5 }),
            "The newest earlier static cache is copied into the world and the earlier ones stay as they were.");

        (install, source) = Fixture(Path.Combine(root, "none"));
        File.Delete(Path.Combine(install, "world", "static.evescache"));
        File.Delete(Path.Combine(install, "cache", "0.1.3", "static.evescache"));
        Check(await Setup(World(install, source, Runner(install, new()))) is InvalidOperationException { Message: var message } &&
            message.StartsWith("The world has no static.evescache yet.", StringComparison.Ordinal),
            "A converted folder without any static cache still asks for one.");
    }

    // The command plan, in order, before Sharper's first start; the copy's passwords travel only through the environment.
    static async Task Plan(string root)
    {
        var (install, source) = Fixture(root);
        // A folder of the player's own that happens to carry the move's name is not the move's to delete.
        Directory.CreateDirectory(Path.Combine(install, OldWorldMove.StagingFolder));
        File.WriteAllText(Path.Combine(install, OldWorldMove.StagingFolder, "notes.txt"), "mine");
        var before = OldInstallChecks.Files(install);
        var runner = Runner(install, new());
        var world = World(install, source, runner);
        Check(OldInstall.Is(install) && !SetupRemoval.Marked(install), "Fixture: the converted folder keeps the released launcher's marker.");
        Check(await Setup(world) is null, "World setup in a converted folder moves the old world.");
        Check(SetupRemoval.Marked(install) && !OldInstall.Is(install), "Once the moved world is ready the folder is this launcher's alone; the released launcher refuses it.");
        Check(PrivateAccess.IsPrivate(Path.Combine(install, "world"), own: true) && PrivateAccess.IsPrivate(Path.Combine(install, "world", "sharper.env"), own: false),
            "World setup makes the world folder, sharper.env with it, this user's alone.");
        var ran = runner.Ran;
        int At(Func<Command, bool> match, string what) => ran.FindIndex(c => match(c)) is int i and >= 0 ? i : throw new Exception("The move ran " + what + ".");
        int[] order =
        [
            At(c => c.Arguments.Contains("world-setup"), "world-setup"),
            At(c => Is(c, "compose") && c.Arguments.TakeLast(4).SequenceEqual(["up", "-d", "--wait", "db"]), "the new world's database alone"),
            At(c => Tool(c) == "pg_dump --version", "the image's pg_dump version"),
            At(c => PgCtl(c, "status"), "pg_ctl status"),
            At(c => PgCtl(c, "start"), "pg_ctl start"),
            At(c => Tool(c).StartsWith("pg_isready", StringComparison.Ordinal), "pg_isready"),
            At(c => Tool(c).EndsWith("SHOW server_version_num", StringComparison.Ordinal), "the old server's version"),
            At(c => Tool(c).StartsWith("pg_dump -h", StringComparison.Ordinal), "pg_dump"),
            At(c => PgCtl(c, "stop"), "pg_ctl stop"),
            At(c => Tool(c).Contains("CREATE DATABASE", StringComparison.Ordinal), "the new database"),
            At(c => Tool(c).StartsWith("pg_restore", StringComparison.Ordinal), "pg_restore"),
            At(c => Tool(c).Contains("COMMENT ON DATABASE", StringComparison.Ordinal), "the database's name"),
            At(c => c.Arguments.Contains("prepare-store"), "prepare-store"),
        ];
        Check(order.Zip(order.Skip(1)).All(pair => pair.First < pair.Second), "The move runs in order: new database, version check, old server, dump, stop, restore, prepare-store.");
        Check(!ran.Any(c => c.Arguments.Contains("--build") || (c.Arguments.Contains("up") && !c.Arguments.Contains("db"))), "Sharper is not started during setup.");
        var dump = ran.Single(c => Tool(c).StartsWith("pg_dump -h", StringComparison.Ordinal));
        string database = OldInstallChecks.Database, restored = Restored(runner);
        Check(Tool(dump) == $"pg_dump -h host.docker.internal -p 56800 -U evesharper -d {database} -Fc -f /move/old-world.dump", "pg_dump copies the old world's database from its port.");
        Check(dump.Environment["PGPASSWORD"] == OldPassword && !dump.Arguments.Contains(OldPassword) && dump.Arguments.Contains("PGPASSWORD"),
            "The old database password reaches pg_dump only through the environment.");
        Check(System.Text.RegularExpressions.Regex.IsMatch(restored, "^es_[0-9a-f]{32}$") && restored != database && Ran(runner, $"CREATE DATABASE {restored}") &&
            !Ran(runner, "DROP DATABASE"), "The old world is restored into a new database of the move's own; no database is dropped.");
        var restore = ran.Single(c => Tool(c).StartsWith("pg_restore", StringComparison.Ordinal));
        Check(Tool(restore) == $"pg_restore -h db -U evesharper -d {restored} --no-owner --no-acl --exit-on-error --single-transaction /move/old-world.dump" &&
            restore.Arguments.Contains("--network") && restore.Arguments.Contains(SharperEnv.Read(Path.Combine(install, "world"))!.Project + "_default") && restore.Environment["PGPASSWORD"] == "secret" &&
            restore.Arguments.Any(a => a.EndsWith(",readonly", StringComparison.Ordinal)), "pg_restore restores into the new world's database on its Compose network.");
        Check(ran.Where(c => Is(c, "run")).All(c => c.File == "docker" && c.Arguments.Take(4).SequenceEqual(["run", "--rm", "--pull", "never"]) && c.Arguments.Contains(Image)),
            "Every copy step runs in a one-off container of compose.yaml's database image, never pulling a new one.");
        Check(Path.GetFileName(Staging(dump)).StartsWith(OldWorldMove.StagingFolder + "-", StringComparison.Ordinal) &&
            Path.GetDirectoryName(Staging(dump)) == install, "The dump goes to a staging folder of the move's own.");
        var start = ran.Single(c => PgCtl(c, "start"));
        Check(start.File == Path.Combine(install, "support-v1", "postgres", "bin", "pg_ctl.exe") && start.OutputUnread &&
            start.Arguments.SequenceEqual(["start", "-w", "-t", "600", "-D", Path.Combine(install, "pgdata"), "-l", Path.Combine(install, "postgres.log"),
                "-o", "-h 127.0.0.1 -p 56800 -c max_connections=300"]), "The old server starts from its own programs as the earlier launcher started it.");
        Check(OldFilesKept(before, install), "Every old file stays as it was, the player's own world-move folder too.");
        string[] oldStore = File.ReadAllLines(Path.Combine(install, "player.store")), newStore = File.ReadAllLines(Path.Combine(install, "world", "player.store"));
        Check(newStore.Length == oldStore.Length && newStore[1] == restored && newStore.Where((_, at) => at != 1).SequenceEqual(oldStore.Where((_, at) => at != 1)),
            "The new world's store names the moved database and keeps the old store's other lines.");
        Check(File.Exists(Path.Combine(install, "world", "player.store.portraits", "90000001_256.jpg")) &&
            File.Exists(Path.Combine(install, "player.store.portraits", "90000001_256.jpg")), "The players' portraits are copied into the new world and kept in the old.");
        Check(OldInstall.Read(install)!.Moved != null && OldInstall.PendingMove(install) == null, "The move is recorded.");
        Check(NoMoveLeft(install), "The move's staging folder and journal are removed after the restore.");
        Check(File.Exists(Path.Combine(install, SetupRemoval.ReadyFile)), "The world is set up.");

        runner.Ran.Clear();
        Check(await Setup(world) is null && !runner.Ran.Any(c => Tool(c).StartsWith("pg_", StringComparison.Ordinal) || PgCtl(c, "start")),
            "Setting the world up again moves nothing.");
    }

    // A failed restore leaves the new world empty and the old one as it was, and says why; a store already in the new
    // world is kept and refused; a copy the move could not take back is named and removed by the next try, which moves.
    static async Task FailureAndRetry(string root)
    {
        var (install, source) = Fixture(root);
        var before = OldInstallChecks.Files(install);
        var failing = Runner(install, new(FailRestore: true));
        var error = await Setup(World(install, source, failing));
        Check(error is OldWorldMove.NotMoved && error.Message.Contains("not moved", StringComparison.Ordinal) && error.Message.Contains("stays empty", StringComparison.Ordinal) &&
            error.Message.Contains("pg_restore", StringComparison.Ordinal), "A failed move says the old world was not moved, and why.");
        string restored = Restored(failing);
        int restore = failing.Ran.FindIndex(c => Tool(c).StartsWith("pg_restore", StringComparison.Ordinal));
        Check(failing.Ran.Skip(restore).Any(c => Tool(c).Contains($"DROP DATABASE IF EXISTS {restored} WITH (FORCE)", StringComparison.Ordinal)) &&
            !failing.Ran.Any(c => Tool(c).Contains("DROP DATABASE", StringComparison.Ordinal) && !Tool(c).Contains(restored, StringComparison.Ordinal)),
            "A failed move drops the database it made, and no other.");
        Check(failing.Ran.Any(c => PgCtl(c, "stop")), "The old server the move started is stopped again.");
        Check(!File.Exists(Path.Combine(install, "world", "player.store")) && !Directory.Exists(Path.Combine(install, "world", "player.store.portraits")) &&
            !File.Exists(Path.Combine(install, SetupRemoval.ReadyFile)), "A failed move leaves the new world empty.");
        Check(OldFilesKept(before, install) && OldInstall.PendingMove(install) != null && NoMoveLeft(install),
            "A failed move leaves the old world as it was, still to move.");
        Check(OldInstall.Is(install) && !SetupRemoval.Marked(install), "After a failed move the released launcher still opens and hosts the folder.");

        // A store the move did not make is kept, and the move says why it stopped before restoring anything.
        string store = Path.Combine(install, "world", "player.store");
        File.WriteAllText(store, "the player's own");
        var refused = Runner(install, new());
        error = await Setup(World(install, source, refused));
        Check(error is OldWorldMove.NotMoved && error.Message.Contains("already holds", StringComparison.Ordinal) && File.ReadAllText(store) == "the player's own" &&
            !Ran(refused, "CREATE DATABASE") && !Ran(refused, "DROP DATABASE") && OldInstall.PendingMove(install) != null && NoMoveLeft(install),
            "A store already in the new world is kept and refused; nothing is restored or dropped.");
        File.Delete(store);

        // A copy whose removal fails is named, stays in the journal, and the next try removes it first.
        var stuck = Runner(install, new(FailRestore: true, FailDrop: true));
        error = await Setup(World(install, source, stuck));
        string left = Restored(stuck);
        Check(error is OldWorldMove.NotMoved && error.Message.Contains("still holds part of its copy", StringComparison.Ordinal) && error.Message.Contains(left, StringComparison.Ordinal) &&
            !error.Message.Contains("stays empty", StringComparison.Ordinal) && OldWorldMove.ReadJournal(install)?.Database == left,
            "A move whose copy could not be removed says so and keeps it in its journal.");
        var retry = Runner(install, new());
        Check(await Setup(World(install, source, retry)) is null, "A retry moves the old world.");
        int drop = retry.Ran.FindIndex(c => Tool(c).Contains($"DROP DATABASE IF EXISTS {left} WITH (FORCE)", StringComparison.Ordinal));
        Check(drop >= 0 && drop < retry.Ran.FindIndex(c => Tool(c).Contains("CREATE DATABASE", StringComparison.Ordinal)) &&
            OldInstall.Read(install)!.Moved != null && File.ReadAllLines(store)[1] == Restored(retry) && NoMoveLeft(install),
            "The retry first drops the copy the earlier try left, then moves the world and records it.");
    }

    // A move stopped while the old server starts stops that server again and leaves nothing of its own.
    static async Task Stopped(string root)
    {
        var (install, source) = Fixture(root);
        var runner = Runner(install, new(CancelStart: true));
        var error = await Setup(World(install, source, runner));
        Check(error is OperationCanceledException, "A stopped move stays stopped.");
        Check(runner.Ran.FindIndex(c => PgCtl(c, "stop")) > runner.Ran.FindIndex(c => PgCtl(c, "start")) && runner.Ran.Any(c => PgCtl(c, "start")),
            "The old server a stopped move was starting is stopped again.");
        Check(OldInstall.PendingMove(install) != null && NoMoveLeft(install), "A stopped move leaves the old world to move and nothing of its own.");
    }

    // A world setup that fails after the copy takes the copy back; the move is recorded only once the world is ready.
    static async Task OwnerFails(string root)
    {
        var (install, source) = Fixture(root);
        var runner = Runner(install, new(FailOwner: true));
        var error = await Setup(World(install, source, runner));
        string restored = Restored(runner);
        Check(error is OldWorldMove.NotMoved && error.Message.Contains("create-identity", StringComparison.Ordinal) && error.Message.Contains("stays empty", StringComparison.Ordinal),
            "A setup that fails after the move says the old world was not moved, and why.");
        Check(Ran(runner, $"DROP DATABASE IF EXISTS {restored} WITH (FORCE)") && !File.Exists(Path.Combine(install, "world", "player.store")) &&
            !Directory.Exists(Path.Combine(install, "world", "player.store.portraits")) && NoMoveLeft(install), "The moved copy is taken back.");
        Check(OldInstall.PendingMove(install) != null && !File.Exists(Path.Combine(install, SetupRemoval.ReadyFile)), "The move is not recorded and the world is not set up.");
        Check(OldInstall.Is(install) && !SetupRemoval.Marked(install), "A setup that fails after the move leaves the folder to the released launcher as before.");
    }

    // A database newer than the image's pg_dump is refused before anything is copied, and the old server stops again.
    static async Task NewerRefused(string root)
    {
        var (install, source) = Fixture(root);
        var runner = Runner(install, new(ServerVersion: "180001"));
        var error = await Setup(World(install, source, runner));
        Check(error != null && error.Message.Contains("PostgreSQL 18, newer than PostgreSQL 17", StringComparison.Ordinal), "A database newer than the image is refused with the versions.");
        Check(!runner.Ran.Any(c => Tool(c).StartsWith("pg_dump -h", StringComparison.Ordinal) || Tool(c).Contains("CREATE DATABASE", StringComparison.Ordinal)),
            "Nothing is copied or restored from a newer database.");
        Check(runner.Ran.Any(c => PgCtl(c, "stop")) && OldInstall.PendingMove(install) != null, "The refused world's server stops and the world stays to move.");
    }

    // A store from before Sharper squashed its migrations goes onto the baseline with Sharper's rebase-migrations.
    static async Task SquashedHistory(string root)
    {
        var (install, source) = Fixture(root);
        var runner = Runner(install, new(SquashedHistory: true, OldRunning: true));
        Check(await Setup(World(install, source, runner)) is null, "A store with the squashed history is moved.");
        int rebase = runner.Ran.FindIndex(c => c.Arguments.Contains("rebase-migrations"));
        Check(rebase > 0 && runner.Ran.Skip(rebase).Any(c => c.Arguments.Contains("prepare-store")), "rebase-migrations runs, then prepare-store again.");
        Check(!runner.Ran.Any(c => PgCtl(c, "start") || PgCtl(c, "stop")), "An old server that already runs is used and left running.");
    }

    // A world the earlier Sharper ran in Docker is copied from its own container, reached through that container's network.
    static async Task DockerWorld(string root)
    {
        var (install, source) = Fixture(root);
        var id = Guid.NewGuid();
        File.WriteAllBytes(Path.Combine(install, "earlier-world.json"), JsonSerializer.SerializeToUtf8Bytes(OldInstall.Read(install)! with
        {
            Database = new OldInstall.KeptDatabase("docker", OldInstallChecks.Database, 56800)
        }));
        File.WriteAllText(Path.Combine(install, "postgres-world.json"), $$"""{"Mode":"docker","Id":"{{id}}","Port":56800}""");
        string container = "evesharper-" + id.ToString("N");
        var runner = Runner(install, new(), command => Is(command, "container", "inspect") ? new(0, "false\n") : null);
        Check(await Setup(World(install, source, runner)) is null, "A Docker world is moved.");
        var ran = runner.Ran;
        var dump = ran.Single(c => Tool(c).StartsWith("pg_dump -h", StringComparison.Ordinal));
        Check(dump.Arguments.Contains("container:" + container) && Tool(dump).StartsWith("pg_dump -h 127.0.0.1 -p 5432 ", StringComparison.Ordinal),
            "pg_dump reaches the old container's database through its network.");
        Check(ran.FindIndex(c => Is(c, "start", container)) < ran.FindIndex(c => c == dump) && ran.FindIndex(c => Is(c, "stop", container)) > ran.FindIndex(c => c == dump),
            "The stopped old container is started for the copy and stopped after it.");
    }

    // The earlier Sharper's own PostgreSQL copy is found by the cluster's major version; a world without its programs is refused.
    static void Programs(string root)
    {
        string install = OldInstallChecks.OldWorld(Path.Combine(root, "install"), ownerIdentity: true, accountList: true);
        File.Delete(Path.Combine(install, "support-v1", "postgres", "bin", "pg_ctl.exe"));
        string programs = Path.Combine(root, "programs");
        var kept = new OldInstall.KeptDatabase("portable", OldInstallChecks.Database, 56800);
        try { OldWorldMove.Locate(install, kept, programs); throw new Exception("A world without its PostgreSQL programs is refused."); }
        catch (OldWorldMove.NotMoved error) { Check(error.Message.Contains("PostgreSQL 17 programs", StringComparison.Ordinal), "The refusal names the missing programs."); }
        foreach (string version in new[] { "16.4.0", "17.2.0", "17.12.0" })
        {
            string exe = Path.Combine(programs, version + "-win-x64", "bin", "pg_ctl.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllBytes(exe, []);
        }
        var old = OldWorldMove.Locate(install, kept, programs);
        Check(old.PgCtl == Path.Combine(programs, "17.12.0-win-x64", "bin", "pg_ctl.exe") && old.Password == OldPassword && old.Database == OldInstallChecks.Database,
            "The newest copy of the cluster's own major version runs it.");
        try { OldWorldMove.Locate(install, kept with { Name = "postgres" }, programs); throw new Exception("A database name Sharper cannot open is refused."); }
        catch (OldWorldMove.NotMoved) { }
    }
}
