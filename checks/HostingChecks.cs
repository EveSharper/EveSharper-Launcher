using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using EveSharper.Launcher;

// Docker, Sharper's source, the Compose command lines, the tools build and start-client, all against fakes: nothing here runs
// Docker, the .NET SDK or an EVE client.
internal static partial class HostingChecks
{
    internal sealed class FakeRunner(Func<Command, CommandResult> reply) : ICommandRunner
    {
        internal readonly List<Command> Ran = [];
        internal readonly List<Command> Launched = [];
        public Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
            Action<string>? error = null)
        {
            // An update's steps run side by side, each with its own commands.
            lock (Ran) Ran.Add(command);
            return Task.FromResult(reply(command));
        }
        public void Launch(Command command) => Launched.Add(command);
    }

    static readonly CommandResult Ok = new(0, "ok"), Failed = new(1, "error");
    // The commit of Sharper's main a fake install runs (main on 2026-12-16).
    static readonly SharperCommit Installed = new("74de6e48c2c0e6f807167c5231a0bd4f3c5289f4", "1105db5e65b51c4c2f277683ab3a2cae9201c3c6",
        DateTimeOffset.Parse("2026-12-16T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    static void Check(bool ok, string purpose) { if (!ok) throw new Exception(purpose); }
    static string Line(Command command) => string.Join(' ', command.Arguments);
    static bool Is(Command command, params string[] start) => command.Arguments.Take(start.Length).SequenceEqual(start);

    static async Task Throws<T>(Func<Task> action, string purpose, string? containing = null) where T : Exception
    {
        try { await action(); }
        catch (T error) when (containing == null || error.Message.Contains(containing, StringComparison.Ordinal)) { return; }
        throw new Exception(purpose);
    }

    internal static async Task Run(string root)
    {
        await Docker();
        await Source(Directory.CreateDirectory(Path.Combine(root, "source-checks")).FullName);
        Compose(Directory.CreateDirectory(Path.Combine(root, "compose-checks")).FullName);
        await Launch(Directory.CreateDirectory(Path.Combine(root, "launch-checks")).FullName);
        await World(Directory.CreateDirectory(Path.Combine(root, "world-checks")).FullName);
        if (OperatingSystem.IsWindows()) await WorldProjects(Directory.CreateDirectory(Path.Combine(root, "project-checks")).FullName);
        Console.WriteLine("Passed Docker, source, Sharper main update, source zip, Compose, tools, start-client, client set and world command checks, and the world's own Compose project.");
    }

    // ----- Docker -----

    static DockerEngine Engine(FakeRunner runner, Func<string, bool>? files = null, List<TimeSpan>? waits = null) =>
        new(runner, files ?? (_ => false), (time, _) => { waits?.Add(time); return Task.CompletedTask; }, new Progress<string>());

    static Func<Command, CommandResult> DockerReplies(bool present = true, bool compose = true, bool engine = true) => command =>
    {
        if (command.File == "docker" && !present) throw new CommandNotFoundException("docker");
        if (Is(command, "version")) return new(0, "27.3.1");
        if (Is(command, "compose", "version")) return compose ? new(0, "2.29.7") : Failed;
        if (Is(command, "info")) return engine ? new(0, "27.3.1") : Failed;
        // docker ps for a project: the world's database and a launcher session's Tools container run.
        if (Is(command, "ps") && command.Arguments.FirstOrDefault(a => a.StartsWith(ProjectLabel, StringComparison.Ordinal)) is { } label)
            return new(0, "") { StandardOutput = $"{label[ProjectLabel.Length..]}-db-1 db False\n{label[ProjectLabel.Length..]}-launcher-tools sharper True\n" };
        return Ok;
    };
    const string ProjectLabel = "label=com.docker.compose.project=";

    static async Task Docker()
    {
        Check(await Engine(new(DockerReplies(present: false))).Detect(default) == DockerState.Missing, "Docker without a CLI is Missing.");
        var atInstallPath = Engine(new(DockerReplies(present: false)), path => path == DockerEngine.InstalledCli);
        Check(await atInstallPath.Detect(default) == DockerState.Ready && atInstallPath.Cli == DockerEngine.InstalledCli,
            "A fresh install's CLI outside PATH is found and used.");
        Check(await Engine(new(DockerReplies(compose: false))).Detect(default) == DockerState.NoCompose, "Docker without Compose is NoCompose.");
        Check(await Engine(new(DockerReplies(engine: false))).Detect(default) == DockerState.Stopped, "A stopped engine is Stopped.");
        Check(await Engine(new(DockerReplies())).Detect(default) == DockerState.Ready, "A running engine with Compose is Ready.");

        var refused = new FakeRunner(DockerReplies(present: false));
        await Throws<InvalidOperationException>(() => Engine(refused).Ensure(false, default), "Ensure without consent must refuse a missing Docker.");
        Check(refused.Ran.All(c => c.File != "winget") && refused.Launched.Count == 0, "Docker is never installed without consent.");

        bool installed = false;
        var installer = new FakeRunner(command =>
        {
            if (command.File == "winget") { installed = true; return Ok; }
            return DockerReplies(present: installed)(command);
        });
        await Engine(installer).Ensure(true, default);
        var winget = installer.Ran.Single(c => c.File == "winget");
        Check(Line(winget) == "install --id Docker.DockerDesktop --exact --source winget --accept-package-agreements --accept-source-agreements",
            "Install runs the exact winget line for Docker Desktop.");
        var failing = new FakeRunner(command => command.File == "winget" ? new(1603, "admin rights refused") : Ok);
        await Throws<IOException>(() => Engine(failing).Install(default), "A failed winget install is reported with its reason.", "Docker Desktop. admin rights refused.");

        int answers = 0;
        var starting = new FakeRunner(command => Is(command, "info") ? ++answers >= 3 ? Ok : Failed : DockerReplies()(command));
        var waits = new List<TimeSpan>();
        await Engine(starting, path => path == DockerEngine.DesktopPath, waits).Ensure(false, default);
        Check(starting.Launched.Single().File == DockerEngine.DesktopPath, "A stopped engine starts Docker Desktop.");
        Check(waits.Count == 2 && waits.All(w => w == TimeSpan.FromSeconds(3)), "Start polls docker info every 3 seconds until it answers.");

        var never = new FakeRunner(command => Is(command, "info") ? Failed : Ok);
        waits.Clear();
        await Throws<TimeoutException>(() => Engine(never, path => path == DockerEngine.DesktopPath, waits).Start(default, TimeSpan.FromSeconds(9)),
            "Start gives up at its limit.");
        Check(waits.Count == 3, "Start polls only until its limit.");
        await Throws<InvalidOperationException>(() => Engine(new(DockerReplies(engine: false))).Start(default), "Start without Docker Desktop explains what to do.");
    }

    // ----- Source -----

    sealed class Archives(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        internal readonly List<Uri> Requested = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(reply(request.RequestUri!));
        }
    }

    static readonly string[] Tree = ["compose.yaml", "compose.local.yaml", "compose.remote.yaml", "Dockerfile", "src/EveSharper.Tools/EveSharper.Tools.csproj"];

    static byte[] Zip(params string[] names)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(name));
            }
        return stream.ToArray();
    }

    // An archive with each entry's Unix mode, as git archive writes it (0 for a plain file).
    static byte[] ModeZip(params (string Name, string Content, int Mode)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content, mode) in entries)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = mode << 16;
                if (!name.EndsWith('/')) using (var open = entry.Open()) open.Write(Encoding.UTF8.GetBytes(content));
            }
        return stream.ToArray();
    }

    static async Task Source(string root)
    {
        var source = SharperSource.GitHub("rrfarmer/EveSharper", "feature/dedicated-server-setup");
        Check(source.Archive.ToString() == "https://codeload.github.com/rrfarmer/EveSharper/zip/feature/dedicated-server-setup", "Archive URL for a branch.");
        var installed = SharperSource.Main.At(Installed);
        Check(SharperSource.Load(Path.Combine(root, "none")).IsMain && installed.Archive.ToString() == "https://codeload.github.com/rrfarmer/EveSharper/zip/" + Installed.Commit,
            "The default source is Sharper's main, and a commit of it is downloaded by its full ID.");
        await Throws<InvalidOperationException>(() => SharperSource.Main.Fetch(root, new HttpClient(new Archives(_ => throw new Exception("No download"))), new Progress<string>(), default),
            "Main is never downloaded as a moving branch, only as one of its commits.");
        Check(SharperSource.Main.Describe.Contains("Sharper's main") && installed.Describe.Contains("Sharper's main at commit " + Installed.Commit[..12]) &&
            !source.IsMain && source.Describe.Contains("not Sharper's main") && SharperSource.Local(root).Describe.Contains("not Sharper's main"),
            "Any source but Sharper's main is named as the player's choice.");
        Check(SharperSource.MainCommitIn(installed.Identity) == Installed with { Date = null } && SharperSource.MainCommitIn(source.Identity) == null &&
            SharperSource.MainCommitIn($"github.com/other/EveSharper commit {Installed.Commit} tree {Installed.Tree}") == null,
            "Tools and trees from an install before the launcher recorded its commit name main's commit; any other source's name none.");
        foreach (var (repository, reference) in new[] { ("rrfarmer", "main"), ("a/b/c", "main"), ("../x", "main"), ("o/r", "../main"), ("o/r", "a//b"), ("o/r", "a b"), ("o/r", "x?y") })
            await Throws<InvalidDataException>(() => Task.FromResult(SharperSource.GitHub(repository, reference)), $"Refuse {repository} at {reference}.");
        await Throws<InvalidDataException>(() => Task.Run(() => SharperSource.Main.At(Installed with { Commit = "main" })),
            "A checked source names a commit, not a branch.");

        // The tree ID of the archive git archive makes (modes as it writes them) is git's: 43b203b6 came from git write-tree.
        var fixture = new (string, string, int)[] { ("top/", "", 0), ("top/a.txt", "a\n", 0), ("top/dir.txt", "a\n", 0), ("top/dir/", "", 0),
            ("top/dir/b.sh", "b\n", 0x81ED), ("top/dir/sub/", "", 0), ("top/dir/sub/c", "c", 0), ("top/link", "a.txt", 0xA1FF) };
        string fixtureZip = Path.Combine(root, "fixture.zip");
        File.WriteAllBytes(fixtureZip, ModeZip(fixture));
        Check(SharperSource.TreeOf(fixtureZip) == "43b203b6aa45f04a7df6a831bae09027372d8222", "An archive's git tree ID is git's own.");
        File.WriteAllBytes(fixtureZip, ModeZip([.. fixture[..4], ("top/dir/b.sh", "b\n", 0), .. fixture[5..]]));
        Check(SharperSource.TreeOf(fixtureZip) != "43b203b6aa45f04a7df6a831bae09027372d8222", "A file's lost executable mode changes the tree ID.");
        foreach (var bad in new[] { ModeZip(("a/x", "", 0), ("b/y", "", 0)), ModeZip(("a/x", "", 0), ("a/x", "", 0)), ModeZip(("a/../x", "", 0)) })
        {
            File.WriteAllBytes(fixtureZip, bad);
            await Throws<InvalidDataException>(() => Task.Run(() => SharperSource.TreeOf(fixtureZip)), "An archive with two top folders, a file twice or a .. path has no tree ID.");
        }
        File.Delete(fixtureZip);

        var branch = SharperSource.GitHub("rrfarmer/EveSharper", "develop");
        byte[] good = Zip(Tree.Select(f => "EveSharper-main/" + f).ToArray());
        byte[] reply = good;
        var handler = new Archives(uri => uri.AbsolutePath.Contains("/missing/")
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(reply) });
        using var http = new HttpClient(handler);
        var progress = new Progress<string>();
        string fetched = await branch.Fetch(root, http, progress, default);
        Check(fetched == Path.Combine(root, SharperSource.FetchedFolder) && File.Exists(Path.Combine(fetched, "compose.yaml")), "Fetch unpacks the tree.");
        Check(branch.Current(root) == fetched && branch.Fetched(root) == fetched, "A fetched tree is the current source.");
        Check(handler.Requested.Single().Host == "codeload.github.com", "Fetch downloads from codeload.");
        Check(installed.Current(root) == fetched && installed.Fetched(root) == null,
            "A tree fetched from a branch is never what a commit of main builds from.");

        reply = Zip(Tree.Select(f => "EveSharper-main/" + f).Concat(["EveSharper-main/NEW"]).ToArray());
        await branch.Fetch(root, http, progress, default);
        Check(File.Exists(Path.Combine(fetched, "NEW")) && Directory.GetDirectories(root).Length == 1, "A new fetch replaces the tree and leaves no temp folders.");

        foreach (var bad in new[] { Zip(Tree.Select(f => "a/" + f).Concat(["b/x"]).ToArray()), Zip(Tree.Select(f => "a/" + f).Skip(1).ToArray()), Zip("../escape/compose.yaml") })
        {
            reply = bad;
            await Throws<Exception>(() => branch.Fetch(root, http, progress, default), "Refuse a malformed source archive.");
            Check(File.Exists(Path.Combine(fetched, "NEW")) && Directory.GetDirectories(root).Length == 1 && !File.Exists(Path.Combine(root, "escape", "compose.yaml")),
                "A refused archive keeps the previous tree.");
        }

        // A commit of main builds only from an archive whose files make that commit's tree.
        reply = good;
        await Throws<InvalidDataException>(() => installed.Fetch(root, http, progress, default),
            "A commit of main refuses an archive that is not its tree.", "not Sharper's commit");
        Check(File.Exists(Path.Combine(fetched, "NEW")) && Directory.GetDirectories(root).Length == 1 && installed.Fetched(root) == null,
            "A refused archive of a commit of main keeps the previous tree and builds nothing from it.");
        File.WriteAllBytes(fixtureZip, good);
        var pinned = SharperSource.Main.At(Installed with { Tree = SharperSource.TreeOf(fixtureZip) });
        File.Delete(fixtureZip);
        Check(await pinned.Fetch(root, http, progress, default) == fetched && !File.Exists(Path.Combine(fetched, "NEW")) &&
            pinned.Fetched(root) == fetched && branch.Fetched(root) == null && SharperSource.BuiltFrom(fetched) == pinned.Identity,
            "An archive with the pinned tree is unpacked and names the commit and tree it came from.");
        Check(handler.Requested.Last().AbsolutePath.EndsWith("/zip/" + Installed.Commit, StringComparison.Ordinal),
            "The pinned source downloads its commit by ID.");

        await Throws<IOException>(() => SharperSource.GitHub("rrfarmer/missing", null).Fetch(root, http, progress, default),
            "A 404 says the repository may be private and names the local folder option.", "source set --folder");

        string local = Path.Combine(root, "local-tree");
        await Throws<InvalidDataException>(() => SharperSource.Local(local).Fetch(root, http, progress, default), "A local folder without Compose files is refused.");
        foreach (var file in Tree) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, file))!); File.WriteAllText(Path.Combine(local, file), ""); }
        var chosen = SharperSource.Local(local);
        int requests = handler.Requested.Count;
        Check(await chosen.Fetch(root, http, progress, default) == local && handler.Requested.Count == requests && chosen.Fetched(root) == local,
            "A local folder is used in place without a download.");
        string world = Path.Combine(root, "settings-root");
        chosen.Save(world);
        Check(SharperSource.Load(world) == chosen && SharperSource.Load(Path.Combine(root, "none")) == SharperSource.Main, "The source choice is saved per install folder.");
        SharperSource.Main.Save(world);
        Check(SharperSource.Load(world) == SharperSource.Main && !File.Exists(Path.Combine(world, SharperSource.SettingsFile)),
            "Going back to Sharper's main keeps no saved choice.");
    }

    // ----- Compose -----

    internal static void WriteEnv(string world, string mode, string project = "sharper-world-abc123", string? named = null)
    {
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "sharper.env"), $"""
            # written by world-setup, quoted as Sharper writes it
            COMPOSE_PROJECT_NAME={project}
            SHARPER_MODE={mode}
            SHARPER_WORLD='{named ?? world}'
            SHARPER_BIND=127.0.0.3
            SHARPER_DB_PASSWORD=secret
            SHARPER_CONNECTION='evesharper://play.example:26000?tls=on&pin={new string('A', 64)}'
            SHARPER_PLAYER_PORT=26000

            """);
    }

    static void Compose(string root)
    {
        string a = ComposeStack.ProjectFor(@"C:\Worlds\My World"), b = ComposeStack.ProjectFor(@"C:\Other\My World");
        Check(System.Text.RegularExpressions.Regex.IsMatch(a, "^sharper-my-world-[0-9a-f]{6}$") && a != b && a == ComposeStack.ProjectFor(@"c:\worlds\my world\"),
            "Project names follow ./sharper: folder name plus a path hash.");

        string source = Path.Combine(root, "src"), world = Path.Combine(root, "world");
        var stack = new ComposeStack("docker", source, world);
        string head = $"compose --project-directory {source} -f {Path.Combine(source, "compose.yaml")} -p p1";
        var build = stack.SetupBuild("p1");
        Check(Line(build) == head + " build sharper", "setup build command line.");
        Check(build.Environment["SHARPER_WORLD"] == world && build.Environment["SHARPER_HOST_WORLD"] == world && build.Environment["SHARPER_UID"] == null &&
            build.Environment["SHARPER_GID"] == null && build.Environment.ContainsKey("COMPOSE_PROJECT_NAME") && build.Environment["COMPOSE_PROJECT_NAME"] == null,
            "Setup names the world and leaves UID/GID unset so the image's user applies.");
        var setup = stack.WorldSetup("p1", WorldMode.Local("127.0.0.3").Options());
        Check(Line(setup) == head + " run --rm --no-deps -e SHARPER_HOST_WORLD sharper tools world-setup --project p1 --mode local --listen 127.0.0.3 --non-interactive",
            "world-setup command line for local play.");

        WriteEnv(world, "local");
        var env = SharperEnv.Read(world)!;
        Check(env == new SharperEnv("sharper-world-abc123", "local", "127.0.0.3", "evesharper://play.example:26000?tls=on&pin=" + new string('A', 64), "26000", world), "sharper.env is parsed with quotes removed.");
        string run = $"compose --project-directory {source} --env-file {Path.Combine(world, "sharper.env")} -p sharper-world-abc123 " +
            $"-f {Path.Combine(source, "compose.yaml")} -f {Path.Combine(source, "compose.local.yaml")}";
        Check(Line(stack.Up(env)) == run + " up -d --build --wait --wait-timeout 900", "up command line.");
        Check(Line(stack.Down(env)) == run + " down", "Stopping the world keeps its database volume.");
        Check(Line(stack.Down(env, removeData: true)) == run + " down --volumes", "Removing the data removes the volume.");
        Check(Line(stack.Status(env)) == run + " ps --all --format json", "status command line.");
        Check(Line(stack.PrepareStore(env)) == run + " run --rm sharper tools prepare-store /world/player.store", "prepare-store command line.");
        var tool = stack.Tool(env, new Dictionary<string, string> { ["EVESHARPER_EVE_PASSWORD"] = "hunter2" }, "create-eve-account", "/world/player.store", "o@x", "pilot");
        Check(Line(tool) == run + " run --rm -e EVESHARPER_EVE_PASSWORD sharper tools create-eve-account /world/player.store o@x pilot" &&
            tool.Environment["EVESHARPER_EVE_PASSWORD"] == "hunter2" && !tool.Arguments.Contains("hunter2"), "A password travels only in the environment.");
        WriteEnv(world, "remote");
        Check(SharperEnv.Read(world)!.Mode == "remote" && stack.Up(SharperEnv.Read(world)!).Arguments.Contains(Path.Combine(source, "compose.remote.yaml")), "A remote world uses compose.remote.yaml.");
        File.WriteAllText(Path.Combine(world, "sharper.env"), "SHARPER_MODE=local\n");
        Throws<InvalidDataException>(() => Task.FromResult(SharperEnv.Read(world)), "An incomplete sharper.env is refused.").GetAwaiter().GetResult();
        Check(SharperEnv.Read(Path.Combine(root, "nothing")) == null, "No sharper.env means no world.");

        var lines = """
            {"Service":"db","State":"running","Health":"healthy"}
            {"Service":"sharper","State":"running","Health":"starting"}
            """;
        Check(ComposeStack.ParseStatus(lines) == new StackStatus(true, false, "db running (healthy), sharper running (starting)"), "Line-form status.");
        var array = """[{"Service":"db","State":"running","Health":"healthy"},{"Service":"sharper","State":"running","Health":"healthy"}]""";
        Check(ComposeStack.ParseStatus(array) is { Running: true, Healthy: true }, "Array-form status.");
        Check(ComposeStack.ParseStatus("""{"Service":"sharper","State":"exited","Health":""}""") is { Running: false, Healthy: false }, "An exited world is stopped.");
        Check(ComposeStack.ParseStatus("") == new StackStatus(false, false, "stopped"), "No containers is stopped.");

        Check(WorldMode.Local().Listen == "127.0.0.2", "Local play defaults to 127.0.0.2.");
        Check(string.Join(' ', new WorldMode("remote-tls", "0.0.0.0", "play.example").Options()) ==
            "--mode remote-tls --listen 0.0.0.0 --address play.example --port 26000 --cert-mode generate", "remote-tls with a generated certificate.");
        Check(string.Join(' ', new WorldMode("remote-tls", "192.168.1.5", "192.168.1.5", 27000, "c.pem", "k.pem").Options()) ==
            "--mode remote-tls --listen 192.168.1.5 --address 192.168.1.5 --port 27000 --cert-mode existing --cert-file /world/player-certificate.pem --key-file /world/player-key.pem",
            "remote-tls with the player's certificate copied into the world.");
        Check(string.Join(' ', new WorldMode("remote-plaintext", "0.0.0.0", "h").Options()) == "--mode remote-plaintext --listen 0.0.0.0 --address h --port 26000",
            "remote-plaintext options.");
        foreach (var bad in new[] { new WorldMode("local", "0.0.0.0"), new WorldMode("local", "::1"), new WorldMode("remote-tls", "0.0.0.0"),
            new WorldMode("remote-plaintext", "0.0.0.0", "h", 26000, "c.pem", "k.pem"), new WorldMode("remote-tls", "0.0.0.0", "h", 26000, "c.pem"),
            new WorldMode("remote-tls", "0.0.0.0", "h", 70000), new WorldMode("lan", "127.0.0.2"), new WorldMode("local", "localhost") })
            Throws<InvalidDataException>(() => { bad.Validate(); return Task.CompletedTask; }, "Refuse " + bad).GetAwaiter().GetResult();
    }

    // ----- Client start (Sharper's start-client) -----

    // What Sharper's start-client --dry-run prints for this client and route (IsolatedClient's dry run).
    static string PlanText(string client, ClientRoute route, string profile = NativeTools.DefaultProfile)
    {
        string bin = Path.Combine(client, "tq", "bin64");
        var text = new StringBuilder();
        text.Append($"Program: {Path.Combine(bin, "exefile.exe")}\r\nFolder: {bin}\r\nArgument: /settingsprofile={profile}\r\n");
        text.Append("Container: EveSharper.Client.0123456789ABCDEF01234567 S-1-15-2-1-2-3-4-5-6-7\r\nCapabilities: none\r\n");
        text.Append("Job: ends every process in it when start-client ends\r\n");
        text.Append($"Read: {client} (kept for later starts until start-client --revoke)\r\nWrite: {Path.Combine(client, "tq", "cache")} (low integrity)\r\n");
        text.Append($"Write: {Path.Combine(client, "tq", "settings_" + profile)} (low integrity)\r\n");
        text.Append("Relay: dotnet.exe EveSharper.Tools.dll client-relay\r\n");
        foreach (var (port, target) in route.Forwards()) text.Append($"Forward: 127.0.0.1:{port} -> {target}\r\n");
        return text.ToString();
    }

    static string Without(string text, string start) =>
        string.Join("\r\n", text.Split("\r\n").Where(line => !line.StartsWith(start, StringComparison.Ordinal)));

    static string Tool(Command command) => command.Arguments[1] + (command.Arguments.Contains("--dry-run") ? " --dry-run" : "");

    // One PC's Sharper start-clients, shared by the runners of every launcher process in a check.
    internal sealed class FakePc
    {
        internal readonly Dictionary<int, FakeStart> Starts = [];
        internal FakeStart? Owner;
        internal int NextId = 4000;
    }

    internal sealed class FakeStart(int id, string folder, string route)
    {
        internal readonly int Id = id;
        internal readonly string Folder = folder, Route = route;
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Break = new(TaskCreationOptions.RunContinuationsAsynchronously), OwnerEnded = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<FakeStart> Members = [];
        internal bool Alone;
    }

    // Sharper's tools for one client folder, as the multi-client start-client behaves: a dry run prints the plan; the first
    // start-client from a folder holds the relay and stays after its own client closes until every joined client has; a
    // later one for the same folder and world joins it, and one for another folder or world is refused with Sharper's
    // reason. A client runs until the player closes it (its entry in Clients), start-client gets Ctrl+Break (ConsoleBreak,
    // recorded in Breaks), or the launcher kills start-client (cancellation, counted in Killed).
    internal sealed class ClientRunner(string client, ClientRoute route, FakePc? pc = null) : ICommandRunner
    {
        internal readonly FakePc Pc = pc ?? new();
        internal readonly List<Command> Ran = [];
        internal readonly List<TaskCompletionSource> Clients = [];
        internal readonly List<Command> Breaks = [];
        // The settings profile of each start-client run, in order.
        internal readonly List<string> Profiles = [];
        internal int CheckFailures, Killed;
        internal bool IgnoreBreaks;
        // start-client opens the client but words its started line in a way this launcher does not know.
        internal bool Renamed;

        public async Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
            Action<string>? error = null)
        {
            if (command.Arguments.Contains(ConsoleBreak.Argument))
            {
                lock (Breaks) Breaks.Add(command);
                FakeStart? target;
                lock (Pc) Pc.Starts.TryGetValue(int.Parse(command.Arguments[^1]), out target);
                if (target == null || target.Finished.Task.IsCompleted) return new(3, "");
                if (!IgnoreBreaks) target.Break.TrySetResult();
                return Ok;
            }
            lock (Ran) Ran.Add(command);
            string tool = command.Arguments[1];
            int named = command.Arguments.ToList().IndexOf("--profile");
            string profile = named < 0 ? NativeTools.DefaultProfile : command.Arguments[named + 1];
            if (tool == "start-client" && command.Arguments.Contains("--dry-run")) return new(0, PlanText(client, route, profile));
            if (tool == "start-client" && !command.Arguments.Contains("--revoke"))
            {
                var output = new StringBuilder();
                void Say(string text) { output.Append(text).Append('\n'); line?.Invoke(text); }
                // start-client writes why it refuses to its error output.
                void Refuse(string text) { output.Append(text).Append('\n'); (error ?? line)?.Invoke(text); }
                string folder = command.Arguments[2];
                // The route, without the client's settings profile: clients with other profiles join one relay.
                string key = string.Join(' ', command.Arguments.Skip(3).TakeWhile(a => a != "--").Where((_, i) => named < 0 || (i + 3 != named && i + 3 != named + 1)));
                lock (Profiles) Profiles.Add(profile);
                FakeStart self;
                FakeStart? owner;
                lock (Pc)
                {
                    self = new(++Pc.NextId, folder, key);
                    owner = Pc.Owner is { Alone: false } held ? held : null;
                    if (owner == null || (owner.Folder == folder && owner.Route == key))
                    {
                        Pc.Starts[self.Id] = self;
                        if (owner == null) Pc.Owner = self; else owner.Members.Add(self);
                    }
                }
                started?.Invoke(self.Id);
                try
                {
                    if (owner != null)
                    {
                        Say("Another start-client runs isolated EVE clients; asking to join its relay.");
                        if (owner.Folder != folder)
                        {
                            Refuse($"Isolated EVE clients from {owner.Folder} run through another start-client, which holds the world's ports at " +
                                "127.0.0.1 on this PC. A client from another folder runs in an AppContainer of its own that cannot reach " +
                                $"that relay: start further clients from {owner.Folder}, or close those clients first.");
                            return new(1, output.ToString());
                        }
                        if (owner.Route != key)
                        {
                            Refuse("Isolated EVE clients from this folder play the world through another start-client. Every EVE client reaches " +
                                "its world at 127.0.0.1 on the same fixed ports (5222, 26000, 26001, 26002, 26003), and the world tells it " +
                                "to find chat and images there, so this PC plays one world at a time: start this client for the world, or " +
                                "close those clients first.");
                            return new(1, output.ToString());
                        }
                    }
                    lock (Clients) Clients.Add(self.Closed);
                    return owner != null ? await Joined(self, Say, output, token) : await Owner(self, Say, output, token);
                }
                finally { self.Finished.TrySetResult(); }
            }
            if (tool == "check-dev-client" && CheckFailures-- > 0) return new(1, "tq/start.ini differs from build 3724492's own file.");
            return Ok;
        }

        async Task<CommandResult> Owner(FakeStart self, Action<string> say, StringBuilder output, CancellationToken token)
        {
            try
            {
                say("Giving the client's AppContainer its folders.");
                say(Renamed ? $"EVE client up (process {int.MaxValue}); start-client stays until the client exits."
                    : $"Started the EVE client (process {int.MaxValue}) in its AppContainer for the world. " +
                    "start-client stays until the client exits; Ctrl+C closes the client.");
                await WhenAny(token, self.Closed.Task, self.Break.Task);
                if (!self.Break.Task.IsCompleted)
                {
                    say("The EVE client and every process it started exited (code 0).");
                    int others;
                    lock (Pc) others = self.Members.Count(m => !m.Finished.Task.IsCompleted);
                    if (others > 0) say($"start-client stays while {others} other EVE client{(others == 1 ? "" : "s")} reach the world through its relay, and ends when the last of them exits.");
                    while (true)
                    {
                        Task[] running;
                        lock (Pc)
                        {
                            running = [.. self.Members.Where(m => !m.Finished.Task.IsCompleted).Select(m => m.Finished.Task)];
                            if (running.Length == 0) self.Alone = true;
                        }
                        if (running.Length == 0)
                        {
                            if (others > 0) say("The last EVE client that reached the world through this start-client exited.");
                            return new(0, output.ToString());
                        }
                        await WhenAny(token, Task.WhenAll(running), self.Break.Task);
                        if (self.Break.Task.IsCompleted) break;
                    }
                }
                int stopped = EndMembers(self);
                say("Stopped: Ctrl+C closed the EVE client" + (stopped > 0 ? $" and the {stopped} other{(stopped == 1 ? "" : "s")} that reached the world through this start-client." : "."));
                return new(0, output.ToString());
            }
            catch (OperationCanceledException)
            {
                // Killed: its jobs close, so every joined client ends with it.
                Interlocked.Increment(ref Killed);
                EndMembers(self);
                throw;
            }
            finally
            {
                lock (Pc) { self.Alone = true; if (Pc.Owner == self) Pc.Owner = null; }
            }
        }

        int EndMembers(FakeStart self)
        {
            FakeStart[] members;
            lock (Pc) { self.Alone = true; members = [.. self.Members.Where(m => !m.Finished.Task.IsCompleted)]; }
            foreach (var member in members) member.OwnerEnded.TrySetResult();
            return members.Length;
        }

        async Task<CommandResult> Joined(FakeStart self, Action<string> say, StringBuilder output, CancellationToken token)
        {
            say($"Started the EVE client (process {int.MaxValue}) in its AppContainer for the world, through the relay of the start-client " +
                "that started the first client from this folder. start-client stays until the client exits; Ctrl+C closes the client.");
            try { await WhenAny(token, self.Closed.Task, self.Break.Task, self.OwnerEnded.Task); }
            catch (OperationCanceledException) { Interlocked.Increment(ref Killed); throw; }
            if (self.OwnerEnded.Task.IsCompleted && !self.Closed.Task.IsCompleted)
            {
                say("The start-client whose relay carried this client to the world ended, so start-client closed the EVE client.");
                return new(1, output.ToString());
            }
            say(self.Break.Task.IsCompleted ? "Stopped: Ctrl+C closed the EVE client." : "The EVE client and every process it started exited (code 0).");
            return new(0, output.ToString());
        }

        static async Task WhenAny(CancellationToken token, params Task[] tasks) => await Task.WhenAny(tasks).WaitAsync(token);

        public void Launch(Command command) { }
    }

    // A claimed install folder with a client of build 3724492, the bundled runtime and built tools (empty files).
    static string FakeInstall(string root, string clientFolder = "client")
    {
        PlayerWorld.Claim(root);
        string client = Path.GetFullPath(Path.Combine(root, clientFolder));
        foreach (var file in new[] { "tq/start.ini", "tq/bin64/exefile.exe", "tq/bin64/blue.dll", "tq/bin64/cacert.pem", "tq/bin64/launchdarkly_stackless_client_sdk.pyd",
            "tq/bin64/packages/certifi/cacert.pem", "tq/code.ccp", "index_tranquility.txt", "ResFiles/0a/0abc" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(client, file))!);
            File.WriteAllText(Path.Combine(client, file), file == "tq/start.ini" ? "[main]\nbuild = 3724492\n" : "");
        }
        foreach (var file in new[] { PlayerWorld.RuntimeFolder + "/dotnet/dotnet.exe", NativeTools.Folder + "/EveSharper.Tools.dll" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file))!);
            File.WriteAllText(Path.Combine(root, file), "");
        }
        File.WriteAllText(Path.Combine(root, NativeTools.Folder, SharperSource.IdentityFile), SharperSource.Main.At(Installed).Identity);
        Installed.Save(root);
        return client;
    }

    static async Task Launch(string root)
    {
        await Plans(Path.Combine(root, "plans"));
        await ToolCommands(Directory.CreateDirectory(Path.Combine(root, "tools")).FullName);
        await Sessions(Path.Combine(root, "sessions"));
        await Clients(Directory.CreateDirectory(Path.Combine(root, "clients")).FullName);
        await StartBound(Directory.CreateDirectory(Path.Combine(root, "start-bound")).FullName);
        if (OperatingSystem.IsWindows()) OldInstall(Path.Combine(root, "old-install"));
        if (OperatingSystem.IsWindows()) await MinimizedClose();
        if (OperatingSystem.IsWindows()) await EndsWithLauncher(root);
        await Throws<System.Text.Json.JsonException>(() => Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<WorldSharing>("""{"Address":"127.0.0.1"}""")),
            "A saved sharing choice without its TLS choice is refused.");
        await Throws<InvalidDataException>(() => { new WorldMode("local", "127.0.0.1").Validate(); return Task.CompletedTask; },
            "A local world never listens on 127.0.0.1, which start-client's relay holds.");
        foreach (var listen in new[] { "0.0.0.0", "127.0.0.1", "::" })
            await Throws<InvalidDataException>(() => { new WorldMode("remote-tls", listen, "play.example", 26000).Validate(); return Task.CompletedTask; },
                $"A shared world never listens on {listen} at a port the host's own client relay needs.", "could not play the world");
        new WorldMode("remote-tls", "192.168.1.5", "play.example", 26000).Validate();
        new WorldMode("remote-plaintext", "0.0.0.0", "play.example", 27000).Validate();
        var network = new[] { IPAddress.Parse("192.168.1.5"), IPAddress.Parse("10.0.0.7") };
        Check(WorldMode.DefaultListen("10.0.0.7", network) == "10.0.0.7" && WorldMode.DefaultListen("play.example", network) == null &&
            WorldMode.DefaultListen("play.example", network[..1]) == "192.168.1.5" && WorldMode.DefaultListen(null, []) == null,
            "A shared world listens by default on the address players enter when it is this PC's, else on this PC's only network address.");
    }

    static async Task Plans(string client)
    {
        const string outdated = "does not run the client in its own AppContainer";
        string pin = new('A', 64);
        var local = ClientRoute.Local(WorldMode.LocalAddress);
        string text = PlanText(client, local);
        var plan = ClientPlan.Parse(text);
        plan.CheckFor(client, local);
        Check(plan.Program == Path.Combine(client, "tq", "bin64", "exefile.exe") && plan.Forwards.Count == 5 && plan.Forwards[26002] == "127.0.0.2:26002",
            "start-client --dry-run output is parsed: program, folder and one forward per world port.");

        // An older Sharper ran the client with the launcher's own environment minus some variables, in no container.
        string older = $"Program: {plan.Program}\r\nFolder: {plan.Folder}\r\nArgument: /LUA:OFF\r\nSet: NO_PROXY=127.0.0.1\r\nUnset: HTTPS_PROXY\r\n";
        foreach (var (bad, purpose) in new[] { (older, "the plan of an older Sharper"), (text + "Unset: HTTPS_PROXY\r\n", "a plan that still unsets variables"),
            (Without(text, "Container: "), "a plan without a container"), (Without(text, "Job: "), "a plan without a kill-on-close job"),
            (text.Replace("Capabilities: none", "Capabilities: internetClient"), "a plan that gives the container capabilities"),
            (Without(text, "Forward: "), "a plan without a relay forward") })
            await Throws<InvalidDataException>(() => Task.FromResult(ClientPlan.Parse(bad)), "Refuse " + purpose + ".", outdated);
        await Throws<InvalidDataException>(() => Task.FromResult(ClientPlan.Parse(Without(text, "Program: "))), "Refuse a plan without a program.", "did not describe");

        string other = Path.Combine(Path.GetDirectoryName(client)!, "other-client");
        foreach (var (bad, purpose) in new[] {
            (text.Replace("-> 127.0.0.2:26002", "-> 127.0.0.1:26002"), "a forward to another address"),
            (Without(text, "Forward: 127.0.0.1:26002 "), "a plan missing a world port"),
            (text + "Forward: 127.0.0.1:9999 -> 127.0.0.2:9999\r\n", "a plan forwarding an extra port"),
            (text.Replace("Program: " + client, "Program: " + other), "a program in another client"),
            (text.Replace("Folder: " + client, "Folder: " + other), "a working folder in another client") })
            await Throws<InvalidDataException>(() => { ClientPlan.Parse(bad).CheckFor(client, local); return Task.CompletedTask; }, "Refuse " + purpose + ".");

        // A world's player listener carries chat, the game, images and the gateway; never the crash-report proxy.
        var pinned = ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, true, pin));
        Check(pinned.Forwards().Count == 4 && !pinned.Forwards().ContainsKey(26002) &&
            pinned.Forwards()[26003] == "gateway through the player listener play.example:26000 over TLS to the pinned key" &&
            pinned.Forwards()[5222] == "chat through the player listener play.example:26000 over TLS to the pinned key",
            "A pinned listener route forwards chat, game, images and gateway over TLS to the pinned key.");
        Check(ClientRoute.Listener(new WorldConnectionLink("192.168.1.5", 27000, false, null)).Forwards()[26001] ==
            "images through the player listener 192.168.1.5:27000 in plaintext", "A plaintext listener route.");
        Check(ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, false, pin)).Tls, "A pin always means TLS.");
        ClientPlan.Parse(PlanText(client, pinned)).CheckFor(client, pinned);

        // Each client of a set keeps its own settings profile, named as the released launcher named them; the plan must
        // start the slot's profile and let the client write only its cache and that profile's folder.
        Check(NativeTools.ProfileFor(1) == "EveSharper" && NativeTools.ProfileFor(2) == "EveSharper-2" && NativeTools.ProfileFor(10) == "EveSharper-10",
            "Slot 1 keeps start-client's default profile, slot N the released launcher's EveSharper-N.");
        string second = PlanText(client, local, "EveSharper-2");
        ClientPlan.Parse(second).CheckFor(client, local, 2);
        string settings = Path.Combine(client, "tq", "settings_EveSharper");
        foreach (var (bad, slot, purpose) in new[] {
            (text, 2, "the first client's profile for the second client"),
            (second, 1, "the second client's profile for the first client"),
            (Without(second, "Argument: /settingsprofile="), 2, "a plan that names no profile"),
            (second.Replace($"Write: {Path.Combine(client, "tq", "settings_EveSharper-2")}", $"Write: {settings}"), 2, "a plan that writes another profile's folder"),
            (second + $"Write: {settings} (low integrity)\r\n", 2, "a plan that also writes another profile's folder"),
            (Without(second, "Write: " + Path.Combine(client, "tq", "cache")), 2, "a plan without the cache folder") })
            await Throws<InvalidDataException>(() => { ClientPlan.Parse(bad).CheckFor(client, local, slot); return Task.CompletedTask; }, "Refuse " + purpose + ".");
        await Throws<InvalidDataException>(() => Task.FromResult(ClientPlan.Parse(second + "Argument: /settingsprofile=Other\r\n")),
            "Refuse a plan that names two profiles.", "twice");
        var system = ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, true, null));
        foreach (var (planned, route, purpose) in new[] { (local, pinned, "a local plan for a listener"), (pinned, system, "a pinned plan for a route without a pin"),
            (system, ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, false, null)), "a TLS plan for a plaintext route"),
            (pinned, ClientRoute.Listener(new WorldConnectionLink("play.example", 26001, true, pin)), "a plan for another port") })
            await Throws<InvalidDataException>(() => { ClientPlan.Parse(PlanText(client, planned)).CheckFor(client, route); return Task.CompletedTask; },
                "Refuse " + purpose + ".", "somewhere other than this world");
        foreach (var link in new[] { new WorldConnectionLink("", 26000, true, null), new WorldConnectionLink("-oProxy", 26000, true, null),
            new WorldConnectionLink("a b", 26000, true, null), new WorldConnectionLink("play.example", 0, true, null), new WorldConnectionLink("play.example", 70000, true, null) })
            await Throws<IOException>(() => Task.FromResult(ClientRoute.Listener(link)), $"Refuse the listener {link.Address}:{link.Port}.");
    }

    static async Task ToolCommands(string root)
    {
        string client = Path.Combine(root, "client"), dotnet = Path.Combine(root, "support", "dotnet", "dotnet.exe"), pin = new('A', 64);
        var runner = new FakeRunner(_ => Ok);
        var tools = new NativeTools(runner, dotnet, Path.Combine(root, NativeTools.Folder));
        var local = ClientRoute.Local(WorldMode.LocalAddress);
        var dry = tools.StartClient(client, local, ["/windowed"], dryRun: true);
        Check(dry.File == dotnet && dry.Arguments.SequenceEqual([tools.Dll, "start-client", client, "--world", "127.0.0.2", "--dry-run", "--", "/windowed"]) &&
            dry.Environment["DOTNET_ROOT"] == Path.GetDirectoryName(dotnet) && dry.Environment.ContainsKey("DOTNET_ROLL_FORWARD") && dry.Environment["DOTNET_ROLL_FORWARD"] == null,
            "start-client for a world on this PC runs natively on the bundled runtime, with the client's arguments after --.");
        Check(tools.StartClient(client, local, ["/windowed"], 3, dryRun: true).Arguments.SequenceEqual([tools.Dll, "start-client", client, "--world", "127.0.0.2",
            "--profile", "EveSharper-3", "--dry-run", "--", "/windowed"]) && !tools.StartClient(client, local, [], 1).Arguments.Contains("--profile"),
            "A later client's start-client names its profile before the client's arguments; the first client's names none.");
        Check(tools.StartClient(client, ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, true, pin)), []).Arguments
            .SequenceEqual([tools.Dll, "start-client", client, "--remote", "play.example:26000", "--tls", "--pin", pin]), "start-client to a pinned listener.");
        Check(tools.StartClient(client, ClientRoute.Listener(new WorldConnectionLink("[fd00::5]", 26000, false, null)), []).Arguments
            .SequenceEqual([tools.Dll, "start-client", client, "--remote", "[fd00::5]:26000"]), "start-client to a plaintext IPv6 listener.");
        await tools.ConfigureClient(client, true, default);
        await tools.Revoke(client, default);
        Check(runner.Ran[0].Arguments.SequenceEqual([tools.Dll, "configure-client", client, "--remote"]) &&
            runner.Ran[1].Arguments.SequenceEqual([tools.Dll, "start-client", client, "--revoke"]), "configure-client --remote and start-client --revoke command lines.");

        var planner = new FakeRunner(command => new(0, PlanText(client, local)));
        var plan = await new NativeTools(planner, dotnet, root).Plan(client, local, [], 1, default);
        Check(planner.Ran.Single().Arguments.Contains("--dry-run") && plan.Forwards.Count == 5, "Plan runs the dry run and checks it.");
        var elsewhere = new FakeRunner(_ => new(0, PlanText(client, ClientRoute.Local("127.0.0.3"))));
        await Throws<InvalidDataException>(() => new NativeTools(elsewhere, dotnet, root).Plan(client, local, [], 1, default), "Plan refuses a dry run to another world.");
        // A Sharper before per-client profiles answers --profile with its usage, which names no --profile.
        var older = new FakeRunner(_ => new(2, "EveSharper.Tools start-client <client-dir> [--world <host> | --remote <server>[:<port>] [--tls] [--pin <sha256>]] " +
            "[--gateway-tls] [--dry-run] [client arguments ...] | --revoke"));
        await Throws<InvalidDataException>(() => new NativeTools(older, dotnet, root).Plan(client, local, [], 2, default),
            "A second client is refused, not started with the first one's settings, by a Sharper without --profile.", "gives every client the same settings");

        string sdk = Path.Combine(root, NativeTools.SdkFolder, "dotnet.exe"), source = Path.Combine(root, "source"), output = Path.Combine(root, NativeTools.Folder);
        var publish = NativeTools.Publish(sdk, source, output);
        Check(publish.File == sdk && publish.WorkingDirectory == source && publish.Arguments.SequenceEqual(["publish",
            Path.Combine(source, "src", "EveSharper.Tools", "EveSharper.Tools.csproj"), "-c", "Release", "-o", output, "-p:NuGetAudit=true", "--disable-build-servers"]) &&
            publish.Environment["DOTNET_MULTILEVEL_LOOKUP"] == "0" && publish.Environment["DOTNET_ROOT"] == Path.GetDirectoryName(sdk) &&
            publish.Environment["MSBUILDDISABLENODEREUSE"] == "1", "The tools publish like Sharper's Dockerfile, with only the pinned SDK.");
        Check(NativeTools.Sdk.Name == "dotnet-sdk-10.0.405-win-x64.zip" && NativeTools.SdkFolder == "dotnet-sdk-10.0.405", "The pinned SDK is 10.0.405.");

        // A build replaces the tools only once the new ones exist.
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "EveSharper.Tools.dll"), "old");
        var empty = new FakeRunner(_ => Ok);
        await Throws<InvalidDataException>(() => NativeTools.Build(empty, sdk, source, "built from", output, new Progress<string>(), default), "A build without the tools is refused.");
        Check(File.ReadAllText(Path.Combine(output, "EveSharper.Tools.dll")) == "old", "A failed build keeps the tools in place.");
        var building = new FakeRunner(command =>
        {
            string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(to);
            File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), "new");
            return Ok;
        });
        await NativeTools.Build(building, sdk, source, "built from", output, new Progress<string>(), default);
        Check(File.ReadAllText(Path.Combine(output, "EveSharper.Tools.dll")) == "new" && SharperSource.BuiltFrom(output) == "built from" &&
            Directory.GetDirectories(root).All(d => !Path.GetFileName(d).StartsWith(NativeTools.Folder + ".", StringComparison.Ordinal)),
            "A finished build replaces the tools and leaves no temporary folders.");
    }

    static async Task Sessions(string client)
    {
        var local = ClientRoute.Local(WorldMode.LocalAddress);
        var tools = new NativeTools(new FakeRunner(_ => Ok), "dotnet.exe", Path.GetDirectoryName(client)!);
        var command = tools.StartClient(client, local, []);
        string program = Path.Combine(client, "tq", "bin64", "exefile.exe");
        var fast = TimeSpan.FromMilliseconds(100);
        Task<ClientSession> Start(ClientRunner runner, List<string>? lines = null, Command? start = null) =>
            ClientSession.Start(runner, start ?? command, program, lines == null ? new Progress<string>() : new SyncProgress(lines), default,
                closeLimit: fast, breakLimit: fast);

        var runner = new ClientRunner(client, local);
        var lines = new List<string>();
        var session = await Start(runner, lines);
        Check(!session.Completion.IsCompleted && await Printed(lines, ClientSession.StartedLine),
            "Start returns once start-client says the client started, while start-client still runs.");
        await session.Close();
        int id = runner.Pc.Starts.Keys.Single();
        Check(session.Completion.IsCompletedSuccessfully && runner.Killed == 0 && runner.Breaks.Count == 1 &&
            runner.Breaks[0].Arguments.TakeLast(2).SequenceEqual([ConsoleBreak.Argument, id.ToString()]) &&
            runner.Breaks[0].File == Environment.ProcessPath, "Close sends Ctrl+Break to that start-client's console through the launcher's helper, and does not kill it.");

        runner.IgnoreBreaks = true;
        var stubborn = await Start(runner);
        await stubborn.Close();
        Check(stubborn.Completion.IsCompleted && runner.Killed == 1, "A start-client still running after Ctrl+Break and the limit is killed.");
        runner.IgnoreBreaks = false;

        var closing = await Start(runner);
        runner.Clients[^1].SetResult();
        await closing.Completion;
        Check(closing.ClientExited.IsCompleted, "A client closed by the player ends its start-client.");

        // Several clients from one folder: the first start-client holds the relay and outlives its own client.
        lock (lines) lines.Clear();
        var owner = await Start(runner, lines);
        var joined = await Start(runner, lines);
        Check(await Printed(lines, "Another start-client runs isolated EVE clients; asking to join its relay.") &&
            await Printed(lines, ClientSession.StartedLine, 2), "A later start-client joins the first one's relay and starts.");
        runner.Clients[^2].SetResult();
        await owner.ClientExited.WaitAsync(TimeSpan.FromSeconds(10));
        Check(await Printed(lines, "start-client stays while 1 other") && !owner.Completion.IsCompleted && !joined.ClientExited.IsCompleted,
            "The first client's exited line ends that client while its start-client stays for the joined one.");
        runner.Clients[^1].SetResult();
        await Task.WhenAll(owner.Completion, joined.Completion);
        Check(await Printed(lines, "The last EVE client that reached the world through this start-client exited."), "The first start-client ends after the last joined client.");

        // Ctrl+Break to the first start-client closes every client; a joined start-client says why its client closed.
        owner = await Start(runner);
        joined = await Start(runner);
        await owner.Close();
        await Refused(() => joined.Completion, "The start-client whose relay carried this client to the world ended, so start-client closed the EVE client.",
            "A joined client whose first start-client ended reports Sharper's reason as it is.");

        // Ctrl+Break to a joined start-client closes its own client only. The launcher sent that Ctrl+Break, so the player
        // reads that the client closed, with no Ctrl+C named.
        owner = await Start(runner);
        lock (lines) lines.Clear();
        joined = await Start(runner, lines);
        await joined.Close();
        Check(joined.Completion.IsCompletedSuccessfully && !owner.Completion.IsCompleted, "Closing a joined client leaves the first one running.");
        lock (lines) Check(lines.Contains("Closed the EVE client.") && !lines.Any(l => l.Contains("Ctrl+C closed", StringComparison.Ordinal)),
            "Closing a joined client says the client closed and names no Ctrl+C.");
        await owner.Close();

        // Closing all at once (the window or the world): joined start-clients that end with the first one are no failure.
        owner = await Start(runner);
        joined = await Start(runner);
        await Task.WhenAll(owner.Close(), joined.Close());
        Check(owner.Completion.IsCompletedSuccessfully && joined.Completion.IsCompletedSuccessfully && runner.Killed == 1,
            "Closing every client ends each start-client without a failure and without killing any.");

        // Sharper refuses a second world or another client folder while clients run, and says why.
        owner = await Start(runner);
        var otherWorld = new ClientRunner(client, ClientRoute.Local("127.0.0.4"), runner.Pc);
        lock (lines) lines.Clear();
        await Refused(() => Start(otherWorld, lines, tools.StartClient(client, ClientRoute.Local("127.0.0.4"), [])),
            "Isolated EVE clients from this folder play the world through another start-client.", "A start for another world while clients run is refused with Sharper's reason.");
        // start-client writes its refusal to its error output: the player reads it once, as the failure, not also as progress.
        lock (lines) Check(lines.Count > 0 && !lines.Any(l => l.StartsWith("Isolated EVE clients", StringComparison.Ordinal)),
            "A refusal start-client writes to its error output is the failure only, never also progress.");
        string elsewhere = Path.Combine(Path.GetDirectoryName(client)!, "other-client");
        await Refused(() => Start(new ClientRunner(elsewhere, local, runner.Pc), start: tools.StartClient(elsewhere, local, [])),
            $"Isolated EVE clients from {client} run through another start-client", "A start from another client folder while clients run is refused with Sharper's reason.");
        await owner.Close();
        string held = "Another start-client on this PC, such as one of another Windows user, runs EVE clients or changes their folder permissions, " +
            "and holds the world's ports at 127.0.0.1 (5222, 26000, 26001, 26002, 26003); close it first.";
        await Refused(() => ClientSession.Start(new FakeRunner(_ => new(1, "Plan line\n" + held)), command, program, new Progress<string>(), default),
            held, "A start while another Windows user's start-client holds the PC is refused with Sharper's reason.");

        await Throws<IOException>(() => ClientSession.Start(new FakeRunner(_ => new(3, "Ports 5222, 26000 must be free on 127.0.0.1.")), command, program,
            new Progress<string>(), default), "A start-client that fails before the client starts reports its own reason.", "must be free");
        await Throws<IOException>(() => ClientSession.Start(new FakeRunner(_ => Ok), command, program, new Progress<string>(), default),
            "A start-client that ends without starting the client is reported.", "ended before the EVE client started");
    }

    // A start-client that opens EVE but never says the started line this launcher knows (a Sharper whose wording changed)
    // is stopped at the start limit with that reason, and world.lock and clients.lock are free again: a start cannot hold
    // the world with no end. Without the limit the start never returns, which the 30 s bound turns into a failure.
    static async Task StartBound(string root)
    {
        var link = new WorldConnectionLink("play.example", 26000, true, new string('A', 64));
        string install = Path.Combine(root, "renamed");
        var runner = new ClientRunner(FakeInstall(install), ClientRoute.Listener(link)) { Renamed = true };
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(new FakeRunner(DockerReplies())))
            { ClientStartLimit = TimeSpan.FromMilliseconds(300) };
        Exception? failure = null;
        try { await world.Join(link, default).WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception error) { failure = error; }
        Check(failure is IOException { Message: var said } && said.Contains("did not say the EVE client started within 0.3 seconds", StringComparison.Ordinal),
            "A start-client that never says its client started is stopped at the start limit, with that reason: " + failure?.Message);
        Check(runner.Breaks.Count == 1 && runner.Pc.Starts.Values.All(s => s.Finished.Task.IsCompleted) && !world.ClientsOpen,
            "The start-client stopped at the start limit is closed with Ctrl+Break and ends.");
        bool free;
        try { using (new FileStream(Path.Combine(install, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) free = true; }
        catch (IOException) { free = false; }
        Check(free && SetupRemoval.OpenClients(install) == null, "A start stopped at the start limit releases world.lock and clients.lock.");
    }

    // Whether `count` reported lines start with `start` within 5 s (start-client's lines arrive on other threads).
    static async Task<bool> Printed(List<string> lines, string start, int count = 1)
    {
        for (int wait = 0; wait < 100; wait++)
        {
            lock (lines) if (lines.Count(l => l.StartsWith(start, StringComparison.Ordinal)) >= count) return true;
            await Task.Delay(50);
        }
        return false;
    }

    // A refusal is the IOException whose message is exactly Sharper's reason line (starting with `reason`).
    static async Task Refused(Func<Task> action, string reason, string purpose)
    {
        try { await action(); }
        catch (IOException error) when (error.Message.StartsWith(reason, StringComparison.Ordinal) && !error.Message.Contains('\n') &&
            !error.Message.Contains("exit 1", StringComparison.Ordinal)) { return; }
        throw new Exception(purpose);
    }

    internal sealed class SyncProgress(List<string> lines) : IProgress<string>
    {
        public void Report(string value) { lock (lines) lines.Add(value); }
    }

    static async Task Clients(string root)
    {
        string pin = new('A', 64);
        var link = new WorldConnectionLink("play.example", 26000, true, pin);
        var route = ClientRoute.Listener(link);
        var docker = Engine(new FakeRunner(DockerReplies()));

        string empty = Path.Combine(root, "no-client");
        PlayerWorld.Claim(empty);
        await Throws<InvalidOperationException>(() => new PlayerWorld(empty, new Progress<string>(), null, new ClientRunner(empty, route), docker).Join(link, default),
            "Connect without a client asks for the client first.", "Install EVE first.");

        string loose = Path.Combine(root, "loose");
        FakeInstall(loose, ".");
        var looseRunner = new ClientRunner(loose, route);
        await Throws<InvalidOperationException>(() => new PlayerWorld(loose, new Progress<string>(), null, looseRunner, docker).Join(link, default),
            "start-client is refused a client whose files sit in the install folder beside the world.", "directly in the install folder");
        Check(looseRunner.Ran.Count == 0, "Nothing runs for a loose client.");

        string install = Path.Combine(root, "connect");
        string client = FakeInstall(install);
        var runner = new ClientRunner(client, route) { CheckFailures = 1 };
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, docker);
        var first = await world.Join(link, default);
        Check(runner.Ran.Select(Tool).SequenceEqual(["configure-client", "check-dev-client", "restore-client", "configure-client", "check-dev-client",
            "start-client --dry-run", "start-client"]) && runner.Ran.Where(c => Tool(c) == "configure-client").All(c => c.Arguments[^1] == "--remote"),
            "The first client: configure-client --remote, a failing check runs restore-client, configure again, check passes, then plan and start.");
        Check(File.Exists(Path.Combine(install, OldClientContainer.DoneFile)), "The first client takes back an earlier launcher's container grants.");

        runner.Ran.Clear();
        var second = await world.Join(link, default);
        Check(runner.Ran.Select(Tool).SequenceEqual(["start-client --dry-run", "start-client"]) && runner.Clients.Count == 2 && first != second,
            "Another client is its own start-client, without configuring the client again.");
        await Throws<InvalidOperationException>(() => world.Join(new WorldConnectionLink("elsewhere.example", 26000, true, null), default),
            "A client on another world is refused while these are open.", "another world");

        // Another launcher process on the same folder: a connect to the same world joins the set; anything else waits.
        var otherRunner = new ClientRunner(client, route, runner.Pc);
        var other = new PlayerWorld(install, new Progress<string>(), null, otherRunner, docker);
        await other.Join(link, default);
        Check(otherRunner.Ran.Select(Tool).SequenceEqual(["start-client --dry-run", "start-client"]),
            "A connect from another launcher process to the same world opens its own start-client without configuring the client.");
        Check(runner.Profiles.SequenceEqual(["EveSharper", "EveSharper-2"]) && otherRunner.Profiles.SequenceEqual(["EveSharper-3"]),
            "Each open client from the folder, in this launcher process or another, starts with a settings profile of its own.");
        var third = new PlayerWorld(install, new Progress<string>(), null, new ClientRunner(client, route, runner.Pc), docker);
        await Throws<InvalidOperationException>(() => third.Join(new WorldConnectionLink("elsewhere.example", 26000, true, null), default),
            "A connect from another process to another world is refused.", "another world");
        await Throws<IOException>(() => third.RestoreClient(default), "Other actions wait while EVE is open.", SetupRemoval.ClientsOpenMessage);
        await Throws<IOException>(() => Task.FromResult(SetupRemoval.Remove(install, SetupRemoval.Parts.Client)), "Removal waits while EVE is open.", SetupRemoval.ClientsOpenMessage);
        await Throws<InvalidOperationException>(() => third.Remove(SetupRemoval.Parts.Client, default), "Removing the client waits while EVE is open.", "Close EVE");

        // The first start-client outlives its own client while joined clients run, here or in the other process.
        var all = world.ClientCompletion!;
        runner.Clients[0].SetResult();
        await first.ClientExited.WaitAsync(TimeSpan.FromSeconds(10));
        Check(!first.Completion.IsCompleted && !all.IsCompleted && world.ClientsOpen, "Closing the first client keeps its start-client and the others.");
        bool SlotFree(int slot)
        {
            try { using (new FileStream(Path.Combine(install, $"client-slot-{slot}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch (IOException) { return false; }
        }
        for (int wait = 0; wait < 100 && !SlotFree(1); wait++) await Task.Delay(50);
        Check(SlotFree(1) && !SlotFree(2), "A closed client's profile is free for the next client while its start-client stays; an open client's is not.");
        runner.Clients[1].SetResult();
        await second.Completion;
        Check(!all.IsCompleted && world.ClientsOpen, "The first start-client stays while the other process's client runs through its relay.");
        await Throws<IOException>(() => third.RestoreClient(default), "The other process's client still holds the folder.", SetupRemoval.ClientsOpenMessage);
        otherRunner.Clients[0].SetResult();
        await other.ClientCompletion!;
        await all;
        Check(!world.ClientsOpen && world.ClientCompletion == null && !other.ClientsOpen, "The set ends when its last client closes.");
        await third.RestoreClient(default);

        // With nothing open, the next connect prepares the client again.
        runner.Ran.Clear();
        await world.Join(link, default);
        Check(Tool(runner.Ran[0]) == "configure-client" && runner.Profiles[^1] == "EveSharper", "A new set configures the client again and starts with the first profile.");

        // Closing the window or the world: Ctrl+Break to this launcher's start-clients; the first one closes every client,
        // also the other process's, which says why.
        await world.Join(link, default);
        await other.Join(link, default);
        var closedAll = world.ClientCompletion!;
        var otherAll = other.ClientCompletion!;
        await world.CloseClient();
        Check(closedAll.IsCompletedSuccessfully && !world.ClientsOpen && runner.Killed == 0 && runner.Breaks.Count >= 1,
            "Closing ends every client this launcher opened with Ctrl+Break, without a failure and without killing start-client.");
        await Refused(() => otherAll, "The start-client whose relay carried this client to the world ended, so start-client closed the EVE client.",
            "The other launcher process's client closes with the first start-client and shows Sharper's reason.");
        Check(!other.ClientsOpen && otherRunner.Killed == 0, "The other launcher process's set ends too.");
    }

    // EVE ignores a request to close its window while that window is minimized, so the launcher asks only a window that
    // is not, and a minimized client gets start-client's Ctrl+Break at once. A child process of these checks stands in for
    // the client with one window; the checks never ask a window of their own process to close.
    internal const string WindowArgument = "--minimized-window";

    [SupportedOSPlatform("windows")]
    static async Task MinimizedClose()
    {
        string self = Environment.ProcessPath!;
        var start = new System.Diagnostics.ProcessStartInfo(self) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(HostingChecks).Assembly.Location);
        start.ArgumentList.Add(WindowArgument);
        using var child = System.Diagnostics.Process.Start(start)!;
        try
        {
            IntPtr window = IntPtr.Zero;
            for (int wait = 0; wait < 200 && window == IntPtr.Zero; wait++)
            {
                await Task.Delay(50);
                child.Refresh();
                window = child.MainWindowHandle;
            }
            Check(child.Id != Environment.ProcessId && window != IntPtr.Zero && IsIconic(window), "Fixture: the stand-in client shows one minimized window.");
            Check(!ClientSession.AskToClose(child.Id, self) && !child.WaitForExit(500),
                "A minimized client window is not asked to close, so closing the client goes to start-client's Ctrl+Break at once.");
            ShowWindowAsync(window, 9); // SW_RESTORE
            for (int wait = 0; wait < 100 && IsIconic(window); wait++) await Task.Delay(50);
            Check(ClientSession.AskToClose(child.Id, self) && child.WaitForExit(10000), "A client window that is not minimized is asked to close, and closes.");
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    // A launcher that is killed takes its start-clients with it, and the processes they started: a stand-in launcher
    // process runs a stand-in start-client the way the launcher runs one, which starts a stand-in EVE; killing the
    // launcher alone (not its tree) must end both within seconds.
    internal const string LauncherArgument = "--stand-in-launcher", StartClientArgument = "--stand-in-start-client", SleepArgument = "--sleep";

    static System.Diagnostics.ProcessStartInfo Self(params string[] arguments)
    {
        string self = Environment.ProcessPath!;
        var start = new System.Diagnostics.ProcessStartInfo(self) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(HostingChecks).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    internal static async Task StandInLauncher(string pids)
    {
        var start = Self(StartClientArgument, pids);
        var command = new Command(start.FileName, [.. start.ArgumentList]) { EndsWithLauncher = true };
        await SystemCommands.Instance.Run(command, default);
    }

    internal static void StandInStartClient(string pids)
    {
        using var game = System.Diagnostics.Process.Start(Self(SleepArgument))!;
        File.WriteAllText(pids + ".tmp", $"{Environment.ProcessId} {game.Id}");
        File.Move(pids + ".tmp", pids);
        Thread.Sleep(TimeSpan.FromMinutes(1));
    }

    [SupportedOSPlatform("windows")]
    static async Task EndsWithLauncher(string root)
    {
        var tools = new NativeTools(new FakeRunner(_ => Ok), "dotnet.exe", root);
        Check(tools.StartClient("c", ClientRoute.Local("127.0.0.2"), []).EndsWithLauncher && !tools.StartClient("c", ClientRoute.Local("127.0.0.2"), [], dryRun: true).EndsWithLauncher,
            "A start-client that runs a client ends with the launcher; its dry run needs not.");
        string pids = Path.Combine(root, "stand-in.pids");
        var started = new List<System.Diagnostics.Process>();
        using var launcher = System.Diagnostics.Process.Start(Self(LauncherArgument, pids))!;
        try
        {
            for (int wait = 0; wait < 400 && !File.Exists(pids); wait++) await Task.Delay(50);
            Check(File.Exists(pids), "Fixture: the stand-in start-client started its stand-in EVE.");
            foreach (var id in File.ReadAllText(pids).Split(' ').Select(int.Parse)) started.Add(System.Diagnostics.Process.GetProcessById(id));
            launcher.Kill();
            launcher.WaitForExit();
            var limit = System.Diagnostics.Stopwatch.StartNew();
            while (started.Any(p => !p.HasExited) && limit.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            Check(started.All(p => p.HasExited), "Killing the launcher ends its start-client and the EVE client that start-client started.");
        }
        finally
        {
            if (!launcher.HasExited) launcher.Kill(true);
            foreach (var process in started) { if (!process.HasExited) process.Kill(true); process.Dispose(); }
        }
    }

    // The stand-in client: one minimized window, off screen when restored, held until it is closed or for a minute.
    [SupportedOSPlatform("windows")]
    internal static void HoldWindow()
    {
        const uint overlapped = 0x00CF0000, visible = 0x10000000, minimized = 0x20000000;
        IntPtr window = CreateWindowExW(0, "STATIC", "EveSharper launcher check", overlapped | visible | minimized, -3000, -3000, 200, 80,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (IsWindow(window) && limit.Elapsed < TimeSpan.FromMinutes(1))
        {
            while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessageW(ref message); }
            Thread.Sleep(10);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowMessage { public IntPtr Window; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; public uint Private; }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32")] static extern bool PeekMessageW(out WindowMessage message, IntPtr window, uint first, uint last, uint remove);
    [DllImport("user32")] static extern bool TranslateMessage(ref WindowMessage message);
    [DllImport("user32")] static extern IntPtr DispatchMessageW(ref WindowMessage message);

    [DllImport("userenv", CharSet = CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32")] static extern IntPtr FreeSid(IntPtr sid);

    // An install folder whose client an earlier launcher ran in its own AppContainer: the grants go, once.
    [SupportedOSPlatform("windows")]
    static void OldInstall(string root)
    {
        string client = FakeInstall(root), tq = Path.Combine(client, "tq"), runtime = Directory.CreateDirectory(Path.Combine(root, EveSharper.Launcher.OldInstall.SupportFolder, "dotnet")).FullName;
        string cache = Directory.CreateDirectory(Path.Combine(tq, "cache")).FullName, settings = Directory.CreateDirectory(Path.Combine(tq, "settings_EveSharper")).FullName;
        string relay = Directory.CreateDirectory(Path.Combine(root, "relay", "v1")).FullName, exe = Path.Combine(tq, "bin64", "exefile.exe");
        string name = OldClientContainer.NameFor(root);
        Check(name == OldClientContainer.NameFor(root.ToLowerInvariant() + "\\") && name.Length == "EveSharper.Client.".Length + 24,
            "The old container name comes from the install folder, ignoring case and a trailing separator.");
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(name, out var raw));
        SecurityIdentifier sid;
        try { sid = new SecurityIdentifier(raw); }
        finally { FreeSid(raw); }

        FileSystemSecurity Acl(string path) => Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        bool Has(string path) => Acl(path).GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(sid));
        void Grant(string path, bool inherit)
        {
            var rule = new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
                inherit ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);
            if (Directory.Exists(path)) { var dir = new DirectoryInfo(path); var acl = dir.GetAccessControl(); acl.AddAccessRule(rule); dir.SetAccessControl(acl); }
            else { var file = new FileInfo(path); var acl = file.GetAccessControl(); acl.AddAccessRule(rule); file.SetAccessControl(acl); }
        }
        Grant(client, inherit: true);
        string[] granted = [cache, settings, relay, runtime, Path.Combine(client, "index_tranquility.txt")];
        foreach (var path in granted) Grant(path, inherit: false);
        Check(Has(exe), "Fixture: the client's files inherit the old grant.");

        var paths = OldClientContainer.GrantedPaths(root, client, runtime).ToArray();
        Check(granted.All(paths.Contains) && paths.Contains(client) && paths.Contains(tq) && !paths.Contains(root), "Every folder an earlier launcher granted is visited, never the install folder.");
        Check(OldClientContainer.GrantedPaths(root, root, runtime).Take(2).SequenceEqual([root, Path.Combine(root, "tq")]),
            "A loose client's grant was on the install folder itself, which is taken back too.");

        OldClientContainer.Release(root, client, runtime, new Progress<string>());
        Check(!Has(client) && !Has(exe) && !Has(tq) && granted.All(path => !Has(path)), "The old container's grants are gone, inherited ones included.");
        Check(File.ReadAllText(Path.Combine(root, OldClientContainer.DoneFile)) == name, "The release is recorded with the container's name.");
        Grant(client, inherit: false);
        OldClientContainer.Release(root, client, runtime, new Progress<string>());
        Check(Has(client), "The release runs once per install folder.");
    }

    // ----- World -----

    static async Task World(string root)
    {
        // list-eve-accounts exactly as Sharper prints it: before 2026-12-16 (74de6e48) with GM=, since f608ba61 without.
        const string sharper = "Sharper's main at commit 0123456789ab";
        var accounts = PlayerWorld.ParseAccounts("1 alpha GM=False disabled=False\n2 beta_2 GM=True disabled=True\r\n", sharper);
        Check(accounts.Length == 2 && accounts[0] == new WorldAccount("alpha", false, null) && accounts[1].Username == "beta_2" && accounts[1].IsDisabled,
            "list-eve-accounts output of Sharper before f608ba61 (with GM=) is parsed.");
        accounts = PlayerWorld.ParseAccounts("140000001 station-supply disabled=False\n140000002 pilot disabled=True\n", sharper);
        Check(accounts.Length == 2 && accounts[0] == new WorldAccount("station-supply", false, null) && accounts[1].Username == "pilot" && accounts[1].IsDisabled,
            "list-eve-accounts output of current Sharper main (no GM=) is parsed.");
        accounts = PlayerWorld.ParseAccounts("1 alpha\n2 beta disabled=True region=north\n", sharper);
        Check(accounts.Length == 2 && !accounts[0].IsDisabled && accounts[1].IsDisabled, "A field Sharper drops or adds later still parses.");
        Check(PlayerWorld.ParseAccounts("\n", sharper).Length == 0, "A world without accounts lists none.");
        foreach (var unknown in new[] { "Account 1: alpha", "1 alpha disabled=maybe", "1 alpha GM=False disabled=False\nalpha (disabled)" })
            await Throws<InvalidDataException>(() => Task.FromResult(PlayerWorld.ParseAccounts(unknown, sharper)),
                $"An account list the launcher cannot read is an error naming Sharper's version, never \"no accounts\": {unknown}", sharper);
        if (OperatingSystem.IsWindows())
        {
            var printed = await SystemCommands.Instance.Run(new Command("cmd.exe", ["/d", "/c", "echo 1 alpha disabled=False& echo  Container world-db-1  Running 1>&2"]), default);
            Check(printed.StandardOutput.Trim() == "1 alpha disabled=False" && printed.Output.Contains("Container world-db-1", StringComparison.Ordinal),
                "A program's standard output is kept apart from Docker's messages on its error output.");
        }

        // A set-up world whose data is removed: the database volume goes first, through down --volumes, then the files.
        string install = Path.Combine(root, "install"), source = Path.Combine(root, "source");
        foreach (var file in Tree) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, file))!); File.WriteAllText(Path.Combine(source, file), ""); }
        PlayerWorld.Claim(install);
        string own = ComposeStack.ProjectFor(Path.Combine(install, "world"));
        WriteEnv(Path.Combine(install, "world"), "local", own);
        File.WriteAllText(Path.Combine(install, SetupRemoval.ReadyFile), "sharper-world-abc123");
        var runner = new FakeRunner(command => Is(command, "compose") && command.Arguments.Contains("ps") ? new(0, "") : DockerReplies()(command));
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        world.SetSource(SharperSource.Local(source));
        await world.ApplyMode(WorldMode.Local("127.0.0.3"), default);
        Check(runner.Ran.Count == 0, "An unchanged sharing choice does not run world setup again.");
        string worldFolder = Path.Combine(install, "world"), cert = Path.Combine(root, "cert.pem"), key = Path.Combine(root, "key.pem");
        WriteEnv(worldFolder, "remote", own);
        File.WriteAllText(cert, "certificate"); File.WriteAllText(key, "key");
        File.Copy(cert, Path.Combine(worldFolder, PlayerWorld.SuppliedCertificate)); File.Copy(key, Path.Combine(worldFolder, PlayerWorld.SuppliedKey));
        var shared = new WorldMode("remote-tls", "127.0.0.3", "play.example", 26000, cert, key);
        await world.ApplyMode(shared, default);
        Check(runner.Ran.Count == 0, "The same shared world with the same certificate does not run world setup again.");
        Check(world.SavedMode == new WorldMode("remote-tls", "127.0.0.3", "play.example", 26000), "The world's sharing is read back from sharper.env.");
        await world.ApplyMode(world.SavedMode!, default);
        Check(runner.Ran.Count == 0, "The sharing read back from sharper.env is the world's own: applying it runs no world setup.");
        File.WriteAllText(cert, "renewed certificate");
        await Throws<InvalidOperationException>(() => world.ApplyMode(shared, default), "A newly chosen certificate runs world setup again.", "static.evescache");
        WriteEnv(worldFolder, "local", own);
        if (OperatingSystem.IsWindows()) await Accounts(install, source, worldFolder);
        if (OperatingSystem.IsWindows()) await Session(install, source);
        if (OperatingSystem.IsWindows()) await SessionRaces(install, source);
        await Copies(root, install, own);
        await world.Remove(SetupRemoval.Parts.Server, default);
        int removedTools = runner.Ran.FindIndex(c => Line(c) == $"rm -f {own}-launcher-tools");
        Check(removedTools >= 0 && removedTools < runner.Ran.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("down")),
            "Removing the world removes a launcher session's Tools container before Compose takes the world's containers and network down.");
        Check(runner.Ran.All(c => !c.Arguments.Contains("--volumes")) && runner.Ran.Any(c => Line(c) == "image rm evesharper/sharper:local") &&
            File.Exists(Path.Combine(install, "world", "sharper.env")), "Removing the setup keeps the world's database.");
        runner.Ran.Clear();
        // Another launcher action holds world.lock: the removal is refused before the database volume is touched.
        using (new FileStream(Path.Combine(install, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await Throws<IOException>(() => world.Remove(SetupRemoval.Parts.Database, default), "A removal waits for world.lock.");
        Check(!runner.Ran.Any(c => c.Arguments.Contains("--volumes")) && File.Exists(Path.Combine(install, "world", "sharper.env")),
            "A removal that cannot take world.lock deletes nothing, the database volume included.");
        // A selection that is no longer available is refused the same way, before the volume is touched.
        await Throws<IOException>(() => world.Remove(SetupRemoval.Parts.Database | SetupRemoval.Parts.Client, default), "A stale selection is refused.", "available components changed");
        Check(!runner.Ran.Any(c => c.Arguments.Contains("--volumes")), "A refused selection deletes nothing, the database volume included.");
        await world.Remove(SetupRemoval.Parts.Database, default);
        Check(runner.Ran.Count(c => c.Arguments.Contains("--volumes")) == 1 && !Directory.Exists(Path.Combine(install, "world")),
            "Removing the world's data removes its volume and its folder.");
        if (OperatingSystem.IsWindows()) await RemovalRevokes(Path.Combine(root, "revoke"), source);
        if (OperatingSystem.IsWindows()) await ToolsFollowSource(Path.Combine(root, "follow"), source);
        if (OperatingSystem.IsWindows()) await FollowsMain(Path.Combine(root, "main"));
        if (OperatingSystem.IsWindows()) await UpdateCopiesWorld(Path.Combine(root, "update-copy"));
        if (OperatingSystem.IsWindows()) await SourceZip(Path.Combine(root, "zip"));
        if (OperatingSystem.IsWindows()) await ExistingClient(Path.Combine(root, "existing-client"));
        if (OperatingSystem.IsWindows()) await StatusAndDisk(Path.Combine(root, "status-and-disk"));
        if (OperatingSystem.IsWindows()) await ChosenClient(Path.Combine(root, "chosen-client"));
        if (OperatingSystem.IsWindows()) Private(Directory.CreateDirectory(Path.Combine(root, "private")).FullName);
    }

    // Tools built from another source than the chosen one (an earlier launcher's moving branch) are never run: the
    // next use builds them again from the chosen source, and tools that name it are used as they are.
    [SupportedOSPlatform("windows")]
    static async Task ToolsFollowSource(string root, string source)
    {
        string install = Path.Combine(root, "install"), sdk = Path.Combine(install, NativeTools.SdkFolder);
        FakeInstall(install);
        // What the SDK folder held whenever a build ran it.
        var seen = new List<string>();
        var runner = new FakeRunner(command =>
        {
            if (command.Arguments.FirstOrDefault() == "publish")
            {
                seen.Add(string.Join("|", Directory.GetFiles(sdk, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(file => Path.GetRelativePath(sdk, file) + "=" + File.ReadAllText(file))));
                string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(to);
                File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), "rebuilt");
            }
            return Ok;
        });
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner)) { SdkArchive = FakeSdk(install) };
        int Publishes() => runner.Ran.Count(c => c.Arguments.FirstOrDefault() == "publish");
        await world.ConfigureClient(false, default);
        Check(Publishes() == 0, "Tools built from the chosen source are used as they are.");
        world.SetSource(SharperSource.Local(source));
        runner.Ran.Clear();
        await world.ConfigureClient(false, default);
        int publish = runner.Ran.FindIndex(c => c.Arguments.FirstOrDefault() == "publish"),
            configure = runner.Ran.FindIndex(c => c.Arguments.Skip(1).FirstOrDefault() == "configure-client");
        Check(publish >= 0 && configure > publish && SharperSource.BuiltFrom(Path.Combine(install, NativeTools.Folder)) == SharperSource.Local(source).Identity,
            "Tools built from another source are built again from the chosen one before any of them runs.");
        runner.Ran.Clear();
        await world.ConfigureClient(false, default);
        Check(Publishes() == 0, "Tools built from the chosen source are not built again.");

        // The SDK is checked against its pinned archive before every build: a changed file or an added one is never run.
        const string pristine = "dotnet.exe=host|sdk\\Sdk.dll=sdk";
        Check(seen.SequenceEqual([pristine]) && PrivateAccess.IsPrivate(sdk, own: true), "The SDK is unpacked from its archive into a folder only this user can open.");
        File.AppendAllText(Path.Combine(sdk, "sdk", "Sdk.dll"), " changed");
        File.WriteAllText(Path.Combine(sdk, "sdk", "Planted.dll"), "planted");
        File.WriteAllText(Path.Combine(install, NativeTools.Folder, SharperSource.IdentityFile), "another source");
        await world.ConfigureClient(false, default);
        Check(seen.Count == 2 && seen[1] == pristine, "An SDK changed in the install folder is unpacked again from its archive before it builds anything.");
        File.WriteAllText(Path.Combine(install, "downloads", "fake-sdk.zip"), "not the archive");
        File.WriteAllText(Path.Combine(install, NativeTools.Folder, SharperSource.IdentityFile), "another source");
        await Throws<InvalidDataException>(() => world.ConfigureClient(false, default), "A changed SDK archive is refused before any build.", "pinned download");
        Check(seen.Count == 2, "No build runs with an SDK whose archive changed.");
    }

    // Sharper's main, against a fake GitHub: a new install takes main's newest commit only when its archive makes that
    // commit's tree; a moved main is offered and nothing changes until the player accepts; an accepted update that fails
    // keeps the installed commit, its source, its tools and its image.
    [SupportedOSPlatform("windows")]
    static async Task FollowsMain(string root)
    {
        var archives = new Dictionary<string, byte[]>();
        string scratch = Directory.CreateDirectory(Path.Combine(root, "archives")).FullName;
        // Publishes a commit of main whose tree holds the Compose files and one file naming its version.
        SharperCommit Commit(char id, string version, int day)
        {
            string commit = new(id, 40), zip = Path.Combine(scratch, "tree.zip");
            archives[commit] = Zip(Tree.Concat([version]).Select(f => $"EveSharper-{commit[..7]}/{f}").ToArray());
            File.WriteAllBytes(zip, archives[commit]);
            string tree = SharperSource.TreeOf(zip);
            File.Delete(zip);
            return new(commit, tree, new DateTimeOffset(2026, 12, day, 9, 0, 0, TimeSpan.Zero));
        }
        SharperCommit main = Commit('1', "VERSION-1", 17);
        var github = new Archives(uri =>
        {
            if (uri.Host == "api.github.com" && uri.AbsolutePath == "/repos/rrfarmer/EveSharper/commits/main")
                return new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new {
                    sha = main.Commit, commit = new { tree = new { sha = main.Tree }, committer = new { date = main.Date } } })) };
            if (uri.Host == "codeload.github.com" && uri.AbsolutePath.StartsWith("/rrfarmer/EveSharper/zip/", StringComparison.Ordinal) &&
                archives.TryGetValue(uri.Segments[^1], out var zip))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            return new(HttpStatusCode.NotFound);
        });
        bool publishFails = false, imageFails = false;
        // Image builds still to fail the way Docker Desktop's dropped lookup of a registry failed one in the hosting e2e.
        int unreached = 0;
        // The tools a build writes name the version file of the tree they were built from.
        var runner = new FakeRunner(command =>
        {
            if (command.Arguments.FirstOrDefault() == "publish")
            {
                if (publishFails) return Failed;
                string tree = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(command.Arguments[1])!, "..", ".."));
                string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(to);
                File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), Path.GetFileName(Directory.GetFiles(tree, "VERSION-*").Single()));
                return Ok;
            }
            if (Is(command, "compose") && command.Arguments.Contains("build") && unreached > 0)
            {
                unreached--;
                return new(1, "failed to solve: mcr.microsoft.com/dotnet/aspnet:10.0: failed to resolve source metadata for mcr.microsoft.com/dotnet/aspnet:10.0: " +
                    "failed to do request: Head \"https://mcr.microsoft.com/v2/dotnet/aspnet/manifests/10.0\": dial tcp: lookup mcr.microsoft.com: no such host");
            }
            if (Is(command, "compose") && command.Arguments.Contains("build")) return imageFails ? Failed : Ok;
            if (Is(command, "compose") && command.Arguments.Contains("ps")) return new(0, "");
            return DockerReplies()(command);
        });
        int ImageBuilds() => runner.Ran.Count(c => Is(c, "compose") && c.Arguments.Contains("build"));
        string install = Path.Combine(root, "install"), tools = Path.Combine(install, NativeTools.Folder), fetched = Path.Combine(install, SharperSource.FetchedFolder);
        FakeInstall(install);
        Directory.Delete(tools, true);
        File.Delete(Path.Combine(install, SharperCommit.File));
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner))
            { SdkArchive = FakeSdk(install), Http = new HttpClient(github), RegistryRetry = TimeSpan.Zero };
        int Publishes() => runner.Ran.Count(c => c.Arguments.FirstOrDefault() == "publish");
        bool Downloaded(SharperCommit commit) => github.Requested.Any(uri => uri.AbsolutePath.EndsWith("/zip/" + commit.Commit, StringComparison.Ordinal));
        // The folder runs the commit: it is recorded, its tree is the fetched source, and the tools were built from it.
        bool Runs(SharperCommit commit, string version) => world.InstalledSharper == commit && File.Exists(Path.Combine(fetched, version)) &&
            SharperSource.BuiltFrom(tools) == SharperSource.Main.At(commit).Identity && File.ReadAllText(Path.Combine(tools, "EveSharper.Tools.dll")) == version &&
            !Directory.Exists(Path.Combine(install, PlayerWorld.UpdateFolder)) && !Directory.GetDirectories(install).Any(d => d.Contains(".old-", StringComparison.Ordinal));

        // A new install takes main's newest commit, and only when the archive makes the tree GitHub names for it.
        var real = main;
        main = real with { Tree = Commit('9', "VERSION-9", 17).Tree };
        await Throws<InvalidDataException>(() => world.BuildTools(default), "An archive whose files do not make the resolved commit's tree is refused.", "not Sharper's commit");
        Check(world.InstalledSharper == null && !Directory.Exists(fetched) && !Directory.Exists(tools) && Publishes() == 0 && Downloaded(real),
            "A refused archive of main's newest commit installs nothing and builds nothing.");
        main = real;
        await world.BuildTools(default);
        Check(Runs(real, "VERSION-1") && world.InstalledSharper!.Describe == real.Commit[..12] + " from 2026-12-17",
            "A new install builds main's newest commit and records it with its date.");

        // An update is offered only once main has moved past the installed commit.
        Check(await world.CheckSharperUpdate(default) == null, "No update is offered while main is at the installed commit.");
        var moved = Commit('2', "VERSION-2", 18);
        main = moved;
        Check(await world.CheckSharperUpdate(default) == SharperUpdate.OfMain(real, moved), "An update is offered once main has moved, naming both commits.");

        // Declining is using the folder without accepting: every build stays at the installed commit.
        int publishes = Publishes();
        await world.InstallPlayerTools(default);
        Check(Publishes() == publishes, "Tools of the installed commit are used as they are while an update is offered.");
        await world.FetchSource(default);
        await world.BuildTools(default);
        Check(Runs(real, "VERSION-1") && !Downloaded(moved), "A declined update keeps the installed commit: the source and tools are fetched and built again at it.");

        // A failed update keeps the working version: a tools build that fails, and for a hosted world an image build that
        // fails after the new tools were built.
        publishFails = true;
        await Throws<IOException>(() => world.UpdateSharper(moved, default), "An update whose tools build fails is reported.", "Building Sharper's tools");
        Check(Runs(real, "VERSION-1"), "An update whose tools build fails keeps the installed commit, its source and its tools.");
        publishFails = false;
        WriteEnv(Path.Combine(install, "world"), "local", ComposeStack.ProjectFor(Path.Combine(install, "world")));
        imageFails = true;
        int builds = ImageBuilds();
        await Throws<IOException>(() => world.UpdateSharper(moved, default), "An update whose image build fails is reported.", "Building Sharper's image");
        Check(Runs(real, "VERSION-1"), "A hosted world's update whose image build fails keeps the installed commit, its source and its tools.");
        Check(ImageBuilds() == builds + 1, "An image build that fails for another reason than reaching the network is not tried again.");
        // A registry that cannot be reached twice in a row fails the build, named as Docker said it.
        imageFails = false;
        unreached = 2;
        builds = ImageBuilds();
        await Throws<IOException>(() => world.UpdateSharper(moved, default), "An image build that cannot reach the registry on its second try either is reported.", "no such host");
        Check(ImageBuilds() == builds + 2 && Runs(real, "VERSION-1"), "An image build is tried once more, not again and again, and a failed one keeps the installed version.");
        var tampered = Commit('3', "VERSION-3", 19);
        await Throws<InvalidDataException>(() => world.UpdateSharper(tampered with { Tree = moved.Tree }, default),
            "An update whose archive does not make the resolved commit's tree is refused.", "not Sharper's commit");
        Check(Runs(real, "VERSION-1"), "A refused update archive keeps the installed version.");

        // An accepted update that passes replaces the source and tools together, after the image was built from the new tree.
        // Its first image build fails on a dropped lookup of the registry (the hosting e2e's mcr.microsoft.com "no such host"),
        // and the one more try builds it.
        unreached = 1;
        runner.Ran.Clear();
        await world.UpdateSharper(moved, default);
        Check(ImageBuilds() == 2 && unreached == 0, "An image build that could not reach the registry is tried once more and passes.");
        int image = runner.Ran.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("build"));
        Check(Runs(moved, "VERSION-2") && image > runner.Ran.FindIndex(c => c.Arguments.FirstOrDefault() == "publish") &&
            runner.Ran[image].Arguments[2].StartsWith(Path.Combine(install, PlayerWorld.UpdateFolder), StringComparison.OrdinalIgnoreCase),
            "An accepted update rebuilds the tools and the world's image at main's newest commit and records it.");
        Check(await world.CheckSharperUpdate(default) == null, "No update is offered once the folder runs main's newest commit.");
    }

    // An accepted update of a hosted world, against fakes: the world's database is copied (pg_dump) into world/before-update
    // before anything is replaced, a failed copy stops the update and replaces nothing, and only the latest copy is kept;
    // world restore installs the copy's Sharper again, restores into a new database, points player.store at it and only
    // then drops the database it replaced, and refuses with a plain reason when the copy's source zip is gone. A folder
    // built from a source zip is offered main's newer commit, follows main once the player accepts it, and a GitHub check
    // that fails offers nothing and says nothing.
    [SupportedOSPlatform("windows")]
    internal static async Task UpdateCopiesWorld(string root)
    {
        const string compose = "services:\n  db:\n    image: postgres:17\n  sharper:\n    build: .\n", project = "sharper-throwaway-checks";
        byte[] Archive(string top, string version, DateTimeOffset time, string? comment = null) =>
            GitHubZip(top, comment, time, [.. Tree.Select(f => (f, f == "compose.yaml" ? compose : f, 0)), (version, "", 0)]);
        var archives = new Dictionary<string, byte[]>();
        string scratch = Directory.CreateDirectory(Path.Combine(root, "archives")).FullName;
        // Publishes a commit of main whose tree holds a compose.yaml naming the database image and one file naming its version.
        SharperCommit Commit(char id, string version, int day)
        {
            string commit = new(id, 40), zip = Path.Combine(scratch, "tree.zip");
            var date = new DateTimeOffset(2026, 12, day, 9, 0, 0, TimeSpan.Zero);
            archives[commit] = Archive($"EveSharper-{commit[..7]}", version, date);
            File.WriteAllBytes(zip, archives[commit]);
            string tree = SharperSource.TreeOf(zip);
            File.Delete(zip);
            return new(commit, tree, date);
        }
        SharperCommit main = Commit('4', "VERSION-1", 16);
        bool githubDown = false, githubPrivate = false, dumpFails = false;
        var github = new Archives(uri =>
        {
            if (githubDown) throw new HttpRequestException("No such host is known. (api.github.com:443)");
            if (uri.Host == "api.github.com" && uri.AbsolutePath == "/repos/rrfarmer/EveSharper/commits/main" && !githubPrivate)
                return new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new {
                    sha = main.Commit, commit = new { tree = new { sha = main.Tree }, committer = new { date = main.Date } } })) };
            if (uri.Host == "codeload.github.com" && archives.TryGetValue(uri.Segments[^1], out var zip))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            return new(HttpStatusCode.NotFound);
        });
        // What the fakes saw, in order: tools builds, database commands and their SQL, and the database start and stop.
        var events = new List<string>();
        void Saw(string what) { lock (events) events.Add(what); }
        Command? dumpCommand = null;
        string? sourceAtDump = null, storeAtDrop = null, restoring = null;
        int dumps = 0;
        string StoreOf(string install) => Path.Combine(install, "world", "player.store");
        var runner = new FakeRunner(command =>
        {
            var arguments = command.Arguments.ToList();
            if (arguments.FirstOrDefault() == "publish")
            {
                string tree = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(arguments[1])!, "..", ".."));
                string to = arguments[arguments.IndexOf("-o") + 1];
                Directory.CreateDirectory(to);
                File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), Path.GetFileName(Directory.GetFiles(tree, "VERSION-*").Single()));
                Saw("publish");
                return Ok;
            }
            if (Is(command, "run") && arguments.Contains("pg_dump"))
            {
                string mount = arguments[arguments.IndexOf("--mount") + 1];
                string folder = mount.Split(',').Single(part => part.StartsWith("source=", StringComparison.Ordinal))["source=".Length..];
                string install = Path.GetDirectoryName(Path.GetDirectoryName(folder))!;
                dumpCommand = command;
                sourceAtDump = SharperSource.BuiltFrom(Path.Combine(install, SharperSource.FetchedFolder));
                Saw("pg_dump");
                if (dumpFails) return new(1, "pg_dump: error: connection to server at \"db\" failed");
                File.WriteAllText(Path.Combine(folder, WorldCopy.DumpFile), "dump " + ++dumps);
                return Ok;
            }
            if (Is(command, "run") && arguments.Contains("pg_restore")) { Saw("pg_restore " + arguments[arguments.IndexOf("-d") + 1]); return Ok; }
            if (Is(command, "run") && arguments.Contains("psql"))
            {
                string sql = arguments[arguments.IndexOf("-c") + 1];
                Saw(sql);
                // The database player.store names when a restore first drops a database.
                if (sql.StartsWith("DROP DATABASE", StringComparison.Ordinal) && restoring != null) storeAtDrop ??= File.ReadAllLines(StoreOf(restoring))[1];
                return Ok;
            }
            if (Is(command, "compose") && arguments.Contains("ps")) return new(0, "");
            if (Is(command, "compose") && arguments.Contains("up") && arguments.Contains("db")) Saw("db up");
            if (Is(command, "compose") && arguments.Contains("stop") && arguments.Contains("db")) Saw("db stop");
            if (Is(command, "compose") && arguments.Contains("build")) { Saw("image"); return Ok; }
            return DockerReplies()(command);
        });
        static string Sha256(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        // A world set up in the install: its recorded Compose project (which decides over the older name its sharper.env
        // still holds), its sharper.env and a store naming its database.
        string Recorded(string install) => "sharper-throwaway-recorded-" + Path.GetFileName(install);
        string Hosted(string install)
        {
            string database = "es_" + Guid.NewGuid().ToString("N");
            WriteEnv(Path.Combine(install, "world"), "local", project);
            new WorldProject(Recorded(install), ComposeStack.FullFolder(Path.Combine(install, "world"))).Write(Path.Combine(install, "world"));
            File.WriteAllText(StoreOf(install), "Host=db\n" + database + "\n");
            return database;
        }

        // ----- A world hosted on Sharper's main -----
        string install = Path.Combine(root, "main"), worldFolder = Path.Combine(install, "world"), copyFolder = WorldCopy.In(worldFolder);
        string fetched = Path.Combine(install, SharperSource.FetchedFolder), tools = Path.Combine(install, NativeTools.Folder);
        FakeInstall(install);
        Directory.Delete(tools, true);
        File.Delete(Path.Combine(install, SharperCommit.File));
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner))
            { SdkArchive = FakeSdk(install), Http = new HttpClient(github), RegistryRetry = TimeSpan.Zero };
        bool Runs(PlayerWorld target, string folder, SharperSource source, string version) => target.Source == (source.Tree != null ? SharperSource.Main : source) &&
            (source.Tree == null || target.InstalledSharper?.Commit == source.Ref) &&
            File.Exists(Path.Combine(folder, SharperSource.FetchedFolder, version)) &&
            SharperSource.BuiltFrom(Path.Combine(folder, NativeTools.Folder)) == source.Identity &&
            File.ReadAllText(Path.Combine(folder, NativeTools.Folder, "EveSharper.Tools.dll")) == version &&
            !Directory.Exists(Path.Combine(folder, PlayerWorld.UpdateFolder)) && !Directory.GetDirectories(folder).Any(d => d.Contains(".old-", StringComparison.Ordinal));
        string[] CopyFolders(string target) => Directory.GetDirectories(target, WorldCopy.Folder + "*");
        await world.BuildTools(default);
        var first = main;
        string database = Hosted(install);
        Check(Runs(world, install, SharperSource.Main.At(first), "VERSION-1") && world.LastCopy == null, "The hosted world runs main's first commit and holds no copy yet.");

        // A copy that fails stops the update before anything is replaced, with a plain reason.
        var second = main = Commit('5', "VERSION-2", 17);
        dumpFails = true;
        await Throws<IOException>(() => world.UpdateSharper(second, default), "An update whose world copy fails is refused.", "The world could not be copied, so Sharper was not updated");
        Check(Runs(world, install, SharperSource.Main.At(first), "VERSION-1") && CopyFolders(worldFolder).Length == 0 && events.Contains("pg_dump") &&
            world.LastUpdate!.Single(row => row.Name == InstallPlan.WorldCopy).Failed,
            "A failed world copy stops the update and replaces nothing: the installed commit, its source and tools stay, and no copy is left.");

        // An accepted update copies the world's own database on its own Compose network first, then replaces the source.
        dumpFails = false;
        events.Clear();
        int updateFrom = runner.Ran.Count;
        await world.UpdateSharper(second, default);
        var updateRan = runner.Ran.Skip(updateFrom).ToList();
        int releasedAt = updateRan.FindIndex(c => Line(c) == $"rm -f {world.Env!.Project}-launcher-tools");
        Check(releasedAt >= 0 && releasedAt < updateRan.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("build")),
            "An update removes a launcher session's Tools container before it rebuilds the world's image.");
        var copy = world.LastCopy;
        Check(Runs(world, install, SharperSource.Main.At(second), "VERSION-2") && sourceAtDump == SharperSource.Main.At(first).Identity &&
            copy is { SharperSource.IsMain: true } && copy.Commit == first && copy.Description == "Sharper's main at commit " + first.Describe &&
            copy.Sha256 == Sha256(Path.Combine(copyFolder, WorldCopy.DumpFile)) && File.ReadAllText(Path.Combine(copyFolder, WorldCopy.DumpFile)) == "dump 1",
            "The world's database is copied while the installed source is still in place, recording the Sharper it ran and the dump's SHA-256.");
        var dump = dumpCommand!.Arguments.ToList();
        Check(dump[dump.IndexOf("--network") + 1] == Recorded(install) + "_default" && SharperEnv.Read(worldFolder)!.Project == Recorded(install) && dump.Contains("postgres:17") && dump.Contains("--pull") &&
            dump.SkipWhile(a => a != "pg_dump").SequenceEqual(["pg_dump", "-h", "db", "-U", "evesharper", "-d", database, "-Fc", "-f", "/copy/" + WorldCopy.DumpFile]) &&
            dumpCommand.Environment["PGPASSWORD"] == "secret" && !dump.Contains("secret"),
            "The copy dumps the database player.store names, on the network of the world's recorded project (not sharper.env's older name, nor one from its path), the password only in the environment.");
        Check(events.IndexOf("db up") < events.IndexOf("pg_dump") && events.IndexOf("pg_dump") < events.LastIndexOf("db stop") &&
            world.LastUpdate!.Select(row => row.Name).SequenceEqual([InstallPlan.WorldCopy, InstallPlan.Source, InstallPlan.Tools, InstallPlan.Image]) &&
            world.LastUpdate!.All(row => row.State == StepState.Done && row.Start != null),
            "The update starts the stopped world's database for the copy and stops it after, and shows its steps as rows with their times.");
        Check(PrivateAccess.IsPrivate(copyFolder, own: true), "Only this user can open the world copy.");

        // Only the latest copy is kept, and a later copy that fails keeps it as it was.
        Directory.CreateDirectory(Path.Combine(worldFolder, WorldCopy.Folder + ".new-left-by-a-stopped-copy"));
        var third = main = Commit('6', "VERSION-3", 18);
        await world.UpdateSharper(third, default);
        Check(world.LastCopy!.Commit == second && File.ReadAllText(Path.Combine(copyFolder, WorldCopy.DumpFile)) == "dump 2" &&
            CopyFolders(worldFolder).SequenceEqual([copyFolder]), "Only the latest copy is kept: the one taken before the last update, and no staging folder.");
        var kept = world.LastCopy;
        main = Commit('7', "VERSION-4", 19);
        dumpFails = true;
        await Throws<IOException>(() => world.UpdateSharper(main, default), "A later update whose copy fails is refused.", "could not be copied");
        dumpFails = false;
        Check(world.LastCopy == kept && kept!.Sha256 == Sha256(Path.Combine(copyFolder, WorldCopy.DumpFile)) && CopyFolders(worldFolder).SequenceEqual([copyFolder]) &&
            Runs(world, install, SharperSource.Main.At(third), "VERSION-3"), "A failed copy keeps the last copy as it was.");

        // Restore: the copy's Sharper first, then a new database, then player.store names it, then the old one goes.
        events.Clear();
        restoring = install;
        await world.RestoreCopy(default);
        string restored = File.ReadAllLines(StoreOf(install))[1];
        int reinstall = events.IndexOf("publish"), create = events.IndexOf($"CREATE DATABASE {restored}"), into = events.IndexOf("pg_restore " + restored),
            drop = events.IndexOf($"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        Check(reinstall >= 0 && reinstall < create && create < into && into < drop && storeAtDrop == restored && restored != database &&
            restored.StartsWith("es_", StringComparison.Ordinal) && Runs(world, install, SharperSource.Main.At(second), "VERSION-2") && !events.Contains("pg_dump") &&
            world.LastCopy == kept, "world restore installs the copy's Sharper again, restores into a new database, points player.store at it, then drops the old database.");

        // ----- A world hosted from a source zip -----
        string zipInstall = Path.Combine(root, "zip"), zipWorldFolder = Path.Combine(zipInstall, "world");
        FakeInstall(zipInstall);
        Directory.Delete(Path.Combine(zipInstall, NativeTools.Folder), true);
        File.Delete(Path.Combine(zipInstall, SharperCommit.File));
        var made = new DateTimeOffset(2026, 12, 20, 7, 0, 0, TimeSpan.Zero);
        string zipCommit = new('8', 40), zip = Path.Combine(zipInstall, "EveSharper-main.zip");
        File.WriteAllBytes(zip, Archive("EveSharper-main", "VERSION-Z", made, zipCommit));
        var zipWorld = new PlayerWorld(zipInstall, new Progress<string>(), null, runner, Engine(runner))
            { SdkArchive = FakeSdk(zipInstall), Http = new HttpClient(github), RegistryRetry = TimeSpan.Zero };
        await zipWorld.BuildTools(default);
        var zipSource = zipWorld.Source;
        string zipDatabase = Hosted(zipInstall);
        Check(zipSource.Zip == zip && Runs(zipWorld, zipInstall, zipSource, "VERSION-Z"), "The second install builds from its source zip.");

        // GitHub that cannot be reached, or Sharper's repository still private, offers nothing and reports nothing.
        main = Commit('9', "VERSION-M9", 21);
        githubDown = true;
        Check(await zipWorld.CheckSharperUpdate(default) == null, "A zip install whose GitHub check cannot reach GitHub is offered nothing, without an error.");
        githubDown = false;
        githubPrivate = true;
        Check(await zipWorld.CheckSharperUpdate(default) == null, "A zip install whose GitHub check finds no public main is offered nothing, without an error.");
        githubPrivate = false;

        // Main is offered only when its newest commit is another than the zip's and dated after it; a newer zip is preferred.
        var newest = main;
        main = Commit('8', "VERSION-M8", 21);
        Check(await zipWorld.CheckSharperUpdate(default) == null, "Main at the zip's own commit is not offered.");
        main = Commit('3', "VERSION-M3", 19);
        Check(await zipWorld.CheckSharperUpdate(default) == null, "Main's commit from before the zip is not offered.");
        main = newest;
        var offer = await zipWorld.CheckSharperUpdate(default);
        Check(offer is { FromZip: true, Zip: null } && offer.Newest == newest && offer.Installed == zipSource.Describe &&
            offer.Offered == "Sharper's main at commit " + newest.Describe, "A zip install is offered main's newer commit, naming the zip it runs.");
        string newerZip = Path.Combine(zipInstall, "EveSharper-main (1).zip");
        File.WriteAllBytes(newerZip, Archive("EveSharper-main", "VERSION-Z2", made.AddDays(1), new string('c', 40)));
        Check(await zipWorld.CheckSharperUpdate(default) is { Zip.File: var offeredZip, Newest: null } && offeredZip == newerZip,
            "A newer zip in the folder is offered before main.");
        File.Delete(newerZip);

        // Accepting main copies the world first, then switches the folder to main, and later checks follow main.
        await zipWorld.UpdateSharper(offer!, default);
        var zipCopy = zipWorld.LastCopy;
        Check(Runs(zipWorld, zipInstall, SharperSource.Main.At(newest), "VERSION-M9") && zipCopy is { Commit: null } && zipCopy.SharperSource == zipSource &&
            zipCopy.Description == zipSource.Describe, "Accepting main switches the zip install to main at that commit, after copying the world with the zip's Sharper.");
        Check(await zipWorld.CheckSharperUpdate(default) == null, "Once it follows main, the folder is offered nothing while main stays at its commit.");
        var moved = main = Commit('b', "VERSION-MB", 22);
        Check(await zipWorld.CheckSharperUpdate(default) == SharperUpdate.OfMain(newest, moved), "Once it follows main, a moved main is offered as for any main install.");
        main = newest;
        Environment.SetEnvironmentVariable("EVESHARPER_LAUNCHER_FOLDER", zipInstall);
        try { Check(PlayerWorld.ZipFolder() == zipInstall, "The launcher's folder stays the default install folder once its zip install follows main."); }
        finally { Environment.SetEnvironmentVariable("EVESHARPER_LAUNCHER_FOLDER", null); }

        // Restoring a copy taken with a zip needs that zip in the folder as it was; without it nothing changes.
        string away = Path.Combine(scratch, "EveSharper-main.zip");
        File.Move(zip, away);
        events.Clear();
        await Throws<FileNotFoundException>(() => zipWorld.RestoreCopy(default), "Restoring without the copy's zip is refused.", "that zip is no longer in this folder");
        Check(events.Count == 0 && File.ReadAllLines(StoreOf(zipInstall))[1] == zipDatabase && Runs(zipWorld, zipInstall, SharperSource.Main.At(newest), "VERSION-M9"),
            "A restore refused for its missing zip changes nothing: no build, no database command, the store and the installed Sharper as they were.");
        File.Move(away, zip);
        restoring = zipInstall;
        storeAtDrop = null;
        await zipWorld.RestoreCopy(default);
        Check(Runs(zipWorld, zipInstall, zipSource, "VERSION-Z") && File.ReadAllLines(StoreOf(zipInstall))[1] is var back && back != zipDatabase &&
            storeAtDrop == back && events.Contains($"DROP DATABASE IF EXISTS {zipDatabase} WITH (FORCE)"),
            "With its zip back, the restore builds from that zip again and puts the copy into a new database.");
    }

    // A small SDK archive in the install's downloads, pinned like the real one.
    static PlayerAssets.Archive FakeSdk(string install)
    {
        string downloads = Directory.CreateDirectory(Path.Combine(install, "downloads")).FullName, zip = Path.Combine(downloads, "fake-sdk.zip");
        File.WriteAllBytes(zip, ModeZip(("dotnet.exe", "host", 0), ("sdk/", "", 0), ("sdk/Sdk.dll", "sdk", 0)));
        return new("fake-sdk.zip", new FileInfo(zip).Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zip))));
    }

    // Files only this user can open: a new folder, an existing one with what inherits in it, and a file written whole.
    [SupportedOSPlatform("windows")]
    static void Private(string root)
    {
        string fresh = Path.Combine(root, "fresh", "inner");
        PrivateAccess.Folder(fresh);
        File.WriteAllText(Path.Combine(fresh, "inside"), "x");
        Check(PrivateAccess.IsPrivate(fresh, own: true) && PrivateAccess.IsPrivate(Path.Combine(fresh, "inside"), own: false),
            "A new private folder and what is made in it are this user's alone.");
        string existing = Directory.CreateDirectory(Path.Combine(root, "existing")).FullName, before = Path.Combine(existing, "sharper.env");
        File.WriteAllText(before, "SHARPER_DB_PASSWORD=x");
        var everyone = new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow);
        var shared = new DirectoryInfo(existing).GetAccessControl();
        shared.AddAccessRule(everyone);
        new DirectoryInfo(existing).SetAccessControl(shared);
        Check(!PrivateAccess.IsPrivate(before, own: false), "Fixture: a file in a shared folder is open to everyone.");
        PrivateAccess.Folder(existing);
        Check(PrivateAccess.IsPrivate(existing, own: true) && PrivateAccess.IsPrivate(before, own: false),
            "Making a shared folder private takes everyone else off the files already in it.");
        string file = Path.Combine(root, "owner.dat");
        File.WriteAllText(file, "earlier");
        PrivateAccess.ReplaceFile(file, [1, 2]);
        Check(PrivateAccess.IsPrivate(file, own: true) && File.ReadAllBytes(file).SequenceEqual(new byte[] { 1, 2 }) && Directory.GetFiles(root).Length == 1,
            "A secret file is written whole, this user's alone, with no staging file left.");
    }

    // start-client's kept grant on the client folder is taken back with Sharper's tools: removing the tools takes it back
    // first, and removing the client after the tools went builds them again to take it back.
    [SupportedOSPlatform("windows")]
    static async Task RemovalRevokes(string root, string source)
    {
        string install = Path.Combine(root, "install"), client = FakeInstall(install);
        string state = Directory.CreateDirectory(Path.Combine(root, "start-client")).FullName, kept = OldClientContainer.StartClientState;
        OldClientContainer.StartClientState = state;
        try
        {
            string record = OldClientContainer.StartClientRecord(client);
            File.WriteAllText(record, "kept\t...");
            var runner = new FakeRunner(command =>
            {
                if (command.Arguments.Contains("--revoke")) File.Delete(record);
                if (command.Arguments.FirstOrDefault() == "publish")
                {
                    string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
                    Directory.CreateDirectory(to);
                    File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), "rebuilt");
                }
                return Ok;
            });
            var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner)) { SdkArchive = FakeSdk(install) };
            world.SetSource(SharperSource.Local(source));
            bool Revoked(Command command) => command.Arguments.Skip(1).SequenceEqual(["start-client", client, "--revoke"]);

            await world.Remove(SetupRemoval.Parts.Server, default);
            Check(runner.Ran.Count(Revoked) == 1 && !File.Exists(record) && !Directory.Exists(Path.Combine(install, NativeTools.Folder)),
                "Removing the server tools while start-client keeps a grant runs start-client --revoke first.");

            // A later grant, with the tools gone: removing the client builds them again and takes the grant back.
            File.WriteAllText(record, "kept\t...");
            runner.Ran.Clear();
            await world.Remove(SetupRemoval.Parts.Client, default);
            int publish = runner.Ran.FindIndex(c => c.Arguments.FirstOrDefault() == "publish"), revoke = runner.Ran.FindIndex(Revoked);
            Check(publish >= 0 && revoke > publish && !File.Exists(record) && SetupRemoval.Removed(install, false),
                "Removing the client after the tools rebuilds them and runs start-client --revoke before the client goes.");
        }
        finally { OldClientContainer.StartClientState = kept; }
    }

    // A copied install names the original's world folder and Compose project in its sharper.env: the copy gets a project
    // of its own and its data removal never reaches the original's volume; a moved install keeps its project, and its
    // database is not deleted from the new folder.
    static async Task Copies(string root, string install, string own)
    {
        static void CopyTree(string from, string to)
        {
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
        string original = File.ReadAllText(Path.Combine(install, "world", "sharper.env"));
        string copy = Path.Combine(root, "install-copy"), copyWorld = Path.Combine(copy, "world");
        CopyTree(install, copy);
        var runner = new FakeRunner(command => Is(command, "compose") && command.Arguments.Contains("ps") ? new(0, "") : DockerReplies()(command));
        var copied = new PlayerWorld(copy, new Progress<string>(), null, runner, Engine(runner));
        Check(copied.Env is { } env && env.Project != own && WorldProject.Read(copyWorld) == new WorldProject(env.Project, copyWorld) && env.World == copyWorld,
            "A copied install gets a Compose project of its own and mounts its own world folder.");
        Check(!copied.Configured && File.ReadAllText(Path.Combine(install, "world", "sharper.env")) == original,
            "The copy is set up again before it runs; the original's sharper.env is unchanged.");
        await copied.Remove(SetupRemoval.Parts.Database, default);
        Check(!runner.Ran.Any(c => c.Arguments.Contains(own)) && runner.Ran.Count(c => c.Arguments.Contains("--volumes")) == 1 &&
            File.Exists(Path.Combine(install, "world", "sharper.env")), "Removing the copy's data never runs a command on the original's project.");

        // Moved before the launcher recorded projects: the folder its sharper.env names is gone. It keeps its project, and its
        // database stays.
        string moved = Path.Combine(root, "install-moved"), movedWorld = Path.Combine(moved, "world"), gone = Path.Combine(root, "gone", "world");
        CopyTree(install, moved);
        File.Delete(Path.Combine(movedWorld, WorldProject.FileName));
        string kept = ComposeStack.ProjectFor(gone);
        WriteEnv(movedWorld, "local", kept, gone);
        var movedRunner = new FakeRunner(command => Is(command, "compose") && command.Arguments.Contains("ps") ? new(0, "") : DockerReplies()(command));
        var world = new PlayerWorld(moved, new Progress<string>(), null, movedRunner, Engine(movedRunner));
        Check(world.Env is { } movedEnv && movedEnv.Project == kept && movedEnv.World == movedWorld && world.Configured,
            "A moved install keeps its project and stays set up, now mounting the folder it is in.");
        await Throws<InvalidOperationException>(() => world.Remove(SetupRemoval.Parts.Database, default), "A moved world's database is not deleted from here.", "moved here");
        Check(!movedRunner.Ran.Any(c => c.Arguments.Contains("--volumes")) && File.Exists(Path.Combine(movedWorld, "sharper.env")),
            "The refusal comes before anything is deleted.");
    }

    // A set-up world's accounts, against a Sharper that keeps the accounts it creates: the password is saved on this PC
    // before the account exists, a fresh install's first account included, and a failed creation keeps the password
    // only when the account was made after all.
    static async Task Accounts(string install, string source, string worldFolder)
    {
        File.WriteAllText(Path.Combine(worldFolder, "static.evescache"), "cache");
        string passwords = Path.Combine(install, "account-passwords");
        Check(!Directory.Exists(passwords), "Fixture: a fresh install has no saved passwords yet.");
        var accounts = new List<string>();
        var savedFirst = new List<bool>();
        string fail = "";
        bool unreadable = false;
        var runner = new FakeRunner(command =>
        {
            if (Is(command, "compose") && command.Arguments.Contains("ps")) return new(0, "");
            // Current Sharper main's format (f608ba61, no GM=), with Docker's own messages on the error output.
            if (command.Arguments.Contains("list-eve-accounts"))
                return new(0, " Container world-db-1  Running\n" + string.Concat(accounts.Select((name, at) => $"{at + 1} {name} disabled=False\n")))
                { StandardOutput = unreadable ? "Accounts: " + string.Join(", ", accounts) + "\n" : string.Concat(accounts.Select((name, at) => $"{at + 1} {name} disabled=False\n")) };
            if (command.Arguments.Contains("create-eve-account"))
            {
                string name = command.Arguments[^1];
                savedFirst.Add(File.Exists(PlayerWorld.PasswordFile(install, name)));
                if (fail == "before") return new(1, "The store could not be reached.");
                if (fail != "unlisted") accounts.Add(name);
                if (fail == "after") return new(1, "The connection closed after the account was made.");
                return new(0, "Created EVE account 9.");
            }
            return DockerReplies()(command);
        });
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        world.SetSource(SharperSource.Local(source));
        Check(world.Configured, "Fixture: the world is set up.");

        await world.CreateAccount("pilot", "Pilot-1!", default);
        Check(savedFirst.SequenceEqual([true]) && world.RevealPassword("pilot") == "Pilot-1!" && accounts.SequenceEqual(["pilot"]),
            "A fresh install's first account is created with its password already saved, and the password reveals.");
        Check(PrivateAccess.IsPrivate(passwords, own: true) && PrivateAccess.IsPrivate(PlayerWorld.PasswordFile(install, "pilot"), own: true),
            "Saved passwords and their folder are this user's alone.");

        fail = "before";
        await Throws<IOException>(() => world.CreateAccount("miner", "Miner-1!", default), "A failed creation is reported.", "Creating the account failed");
        Check(!world.HasPassword("miner") && !accounts.Contains("miner"), "A creation that made no account leaves no saved password.");
        fail = "after";
        await Throws<IOException>(() => world.CreateAccount("trader", "Trader-1!", default), "A creation reported as failed is reported.", "Creating the account failed");
        Check(accounts.Contains("trader") && world.RevealPassword("trader") == "Trader-1!", "An account made before its creation failed keeps its saved password.");
        Check(world.RevealPassword("pilot") == "Pilot-1!", "Earlier accounts keep their passwords.");

        // Sharper said it created the account (exit 0), but its list does not show it: the password is never taken back.
        fail = "unlisted";
        await Throws<IOException>(() => world.CreateAccount("hauler", "Hauler-1!", default), "An unconfirmed creation is reported.", "Its password stays saved");
        Check(world.RevealPassword("hauler") == "Hauler-1!", "An account Sharper reported created keeps its saved password though the list does not show it.");
        fail = "";

        // A list the launcher cannot read stops with a message naming Sharper, and the saved account list and passwords stay.
        await world.ReadRoster(default);
        byte[] known = File.ReadAllBytes(Path.Combine(install, "local-accounts.json"));
        Check(world.KnownAccounts.SequenceEqual(["pilot", "trader"]), "Fixture: the saved account list names the world's accounts.");
        unreadable = true;
        await Throws<InvalidDataException>(() => world.ReadRoster(default), "An unreadable account list is an error, not an empty world.", "the Sharper this folder runs");
        await Throws<InvalidDataException>(() => world.CreateAccount("miner", "Miner-1!", default), "No account is created against an unreadable list.", "could not read");
        Check(File.ReadAllBytes(Path.Combine(install, "local-accounts.json")).SequenceEqual(known) && world.KnownAccounts.Length == 2,
            "An unreadable account list leaves the saved account list as it was.");
        Check(!world.HasPassword("miner") && world.RevealPassword("pilot") == "Pilot-1!" && world.RevealPassword("trader") == "Trader-1!",
            "An unreadable account list keeps every saved password.");
        unreadable = false;
        // This window closes as a launcher's does, so the checks after it begin on a world no launcher session holds.
        Check(await world.EndSession(), "Fixture: closing the account check's window ends its session.");
    }

    // The launcher session, against a Sharper that keeps its accounts: the window begins it in the background, account
    // actions run in containers already up (docker exec) with the database started once, the world's accounts are read once
    // per change, the session's end stops the database it started, and stopping the world ends the session first.
    static async Task Session(string install, string source)
    {
        var accounts = new List<string> { "pilot" };
        bool serverUp = false, engine = true, toolsUp = false, databaseUp = false;
        var startGate = new ManualResetEventSlim(true);
        var runner = new FakeRunner(command =>
        {
            if (Is(command, "compose") && command.Arguments.Contains("ps"))
                return new(0, serverUp ? """{"Service":"sharper","State":"running","Health":"healthy"}""" : "");
            if (Is(command, "ps") && command.Arguments.Contains("--filter"))
            {
                string project = command.Arguments.First(a => a.StartsWith(ProjectLabel, StringComparison.Ordinal))[ProjectLabel.Length..];
                return new(0, "") { StandardOutput = (databaseUp || serverUp ? $"{project}-db-1 db False\n" : "") + (serverUp ? $"{project}-sharper-1 sharper False\n" : "") +
                    (toolsUp ? $"{project}-launcher-tools sharper True\n" : "") };
            }
            if (Is(command, "rm", "-f")) toolsUp = false;
            if (Is(command, "compose") && command.Arguments.TakeLast(2).SequenceEqual(["stop", "db"])) databaseUp = false;
            if (StartsTools(command)) { startGate.Wait(); toolsUp = databaseUp = true; }
            if (command.Arguments.Contains("list-eve-accounts"))
                return new(0, "") { StandardOutput = string.Concat(accounts.Select((name, at) => $"{at + 1} {name} disabled=False\n")) };
            if (command.Arguments.Contains("create-eve-account"))
            {
                string name = command.Arguments[^1];
                if (accounts.Contains(name)) return new(1, "That EVE login name already exists.");
                accounts.Add(name);
                return new(0, "Account created: " + name);
            }
            return DockerReplies(engine: engine)(command);
        });
        static bool StartsTools(Command c) => Is(c, "compose") && c.Arguments.Contains("run") && c.Arguments.Contains("infinity");
        // The session starts on a thread of its own: its commands are read under the runner's lock.
        int Starts() { lock (runner.Ran) return runner.Ran.Count(StartsTools); }
        int Lists() { lock (runner.Ran) return runner.Ran.Count(c => c.Arguments.Contains("list-eve-accounts")); }
        int DatabaseStops() { lock (runner.Ran) return runner.Ran.Count(c => Is(c, "compose") && c.Arguments.TakeLast(2).SequenceEqual(["stop", "db"])); }
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        world.SetSource(SharperSource.Local(source));
        string project = world.Env!.Project, tools = project + "-launcher-tools";
        bool Ran(string line) => runner.Ran.Any(c => Line(c) == line);

        // Opening the window on a stopped engine starts nothing: not Docker Desktop, not the database.
        engine = false;
        world.OpenSession();
        Check(world.HasSession, "Fixture: the window's open begins a session.");
        await world.EndSession();
        Check(Starts() == 0 && runner.Launched.Count == 0, "A window opened while Docker is stopped never starts Docker Desktop or the database.");
        engine = true;

        // The window's open returns while the database still starts, and the start runs once.
        startGate.Reset();
        var open = Task.Run(world.OpenSession);
        bool returned = open.Wait(TimeSpan.FromSeconds(10));
        bool startedWhileOpen = SpinWait.SpinUntil(() => Starts() == 1, TimeSpan.FromSeconds(10));
        startGate.Set();
        Check(returned && world.HasSession, "Opening the window begins the session in the background and returns at once.");
        Check(startedWhileOpen, "The session's start (its Tools container and the world's database) begins without an account action.");

        // Account actions run in the session's container, started once for the session.
        var listed = await world.ReadRoster(default);
        WorldAccount[]? shown = null;
        int listsAtReport = -1, listsBeforeCreate = Lists();
        await world.CreateAccount("miner", "Miner-1!", default, kept => { shown = kept; listsAtReport = Lists(); });
        Check(Starts() == 1, "The world's database is started once per session, not once per account action.");
        var toolCommands = runner.Ran.Where(c => c.Arguments.Contains("list-eve-accounts") || c.Arguments.Contains("create-eve-account")).ToList();
        Check(toolCommands.Count > 0 && toolCommands.All(c => Is(c, "exec") && c.Arguments.Contains(tools) && c.Arguments.Contains("/app/sharper-entrypoint")),
            "Account actions run with docker exec in the session's Tools container; none starts a container of its own.");
        Check(listed.Select(a => a.Username).SequenceEqual(["pilot"]) && Lists() == listsBeforeCreate + 1,
            "A creation checks the login against the list already read and reads the world's list once, to confirm the account.");
        Check(shown != null && shown.Select(a => a.Username).SequenceEqual(["pilot", "miner"]) && listsAtReport == listsBeforeCreate,
            "A creation reports the new account in the kept list before its confirming read, so the window shows it at once.");
        Check(world.Roster!.Select(a => a.Username).SequenceEqual(["pilot", "miner"]), "The confirmed list is the kept list the window shows.");

        // A login already in the kept list is refused without asking Sharper.
        int ranBefore = runner.Ran.Count;
        await Throws<IOException>(() => world.CreateAccount("PILOT", "Pilot-2!", default), "A taken login is refused.", "already exists");
        Check(runner.Ran.Count == ranBefore && world.RevealPassword("pilot") != "Pilot-2!", "A login the kept list holds is refused from that list, and no password changes.");

        // A login made elsewhere since the kept list was read: Sharper refuses it, and the earlier saved password stays.
        accounts.Add("trader");
        string traderFile = PlayerWorld.PasswordFile(install, "trader");
        PrivateAccess.Folder(Path.GetDirectoryName(traderFile)!);
        PrivateAccess.ReplaceFile(traderFile, PlayerWorld.Protect("Trader-old!"));
        await Throws<IOException>(() => world.CreateAccount("trader", "Trader-new!", default), "A login Sharper says exists is refused.", "already exists");
        Check(world.RevealPassword("trader") == "Trader-old!" && world.Roster == null,
            "A login Sharper says already exists keeps the password saved for it before, and its list is read again when next shown.");

        // The session's end removes its container and stops the database it started.
        Check(await world.EndSession() && !world.HasSession && Ran($"rm -f {tools}") && DatabaseStops() > 0,
            "Closing the window removes the session's Tools container and stops the world's database.");
        int stopsAfterEnd = DatabaseStops();

        // A command line ends its session when it is done with the folder.
        await using (world.SessionScope()) await world.ReadRoster(default);
        Check(Starts() == 2 && !world.HasSession && DatabaseStops() == stopsAfterEnd + 1,
            "A command's session starts the database once and stops it when the command ends.");

        // A running world's own Sharper container takes the commands: no Tools container, and the world keeps its database.
        serverUp = true;
        int ranBeforeServer = runner.Ran.Count;
        await world.ReadRoster(default);
        var listCommand = runner.Ran.Skip(ranBeforeServer).Single(c => c.Arguments.Contains("list-eve-accounts"));
        Check(Is(listCommand, "compose") && listCommand.Arguments.Contains("exec") && listCommand.Arguments.Contains("sharper") && Starts() == 2,
            "With the world running, account actions run in its own Sharper container and start nothing.");
        int stops = DatabaseStops();
        Check(!await world.EndSession() && DatabaseStops() == stops,
            "Ending a session on a running world leaves the world's database running.");

        // Stopping the world ends the session first, so Compose takes down the network the session's container shared.
        serverUp = false;
        await world.ReadRoster(default);
        runner.Ran.Clear();
        await world.Stop();
        int removed = runner.Ran.FindIndex(c => Line(c) == $"rm -f {tools}");
        Check(removed >= 0 && removed < runner.Ran.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("down")) && !world.HasSession,
            "Stopping the world removes the session's Tools container before Compose takes the world down.");
        // Another launcher's session on this world goes too.
        var other = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        runner.Ran.Clear();
        await other.Stop();
        removed = runner.Ran.FindIndex(c => Line(c) == $"rm -f {tools}");
        Check(removed >= 0 && removed < runner.Ran.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("down")),
            "Stopping the world removes the Tools container of another launcher's session on it.");
    }

    // ----- The world's Compose project -----

    // Docker as the world's database meets it: a volume per Compose project, holding the password the database was first
    // made with. world-setup acts as Sharper's: a sharper.env already there keeps its COMPOSE_PROJECT_NAME and password
    // and refuses another --project; a new one gets --project and a password of its own.
    sealed class Volumes
    {
        internal readonly Dictionary<string, string> Passwords = [];
        // The record each world-setup found in the world folder when it ran.
        internal readonly List<WorldProject?> RecordAtSetup = [];
        internal FakeRunner Runner() => new(command =>
        {
            if (Is(command, "compose") && command.Arguments.Contains("ps")) return new(0, "");
            if (Is(command, "compose") && command.Arguments.Contains("world-setup"))
            {
                string world = command.Environment["SHARPER_WORLD"]!, asked = After(command, "--project");
                RecordAtSetup.Add(WorldProject.Read(world));
                var previous = Values(Path.Combine(world, "sharper.env"));
                string project = previous.GetValueOrDefault("COMPOSE_PROJECT_NAME") ?? asked;
                if (asked != project) return new(1, $"This world belongs to the Compose project {project}. Keep that name.");
                WriteEnv(world, "local", project);
                string password = previous.GetValueOrDefault("SHARPER_DB_PASSWORD") ?? Guid.NewGuid().ToString("N");
                SharperEnv.Rewrite(world, new Dictionary<string, string> { ["SHARPER_DB_PASSWORD"] = password });
                return Ok;
            }
            if (Is(command, "compose") && command.Arguments.Contains("prepare-store"))
            {
                string project = After(command, "-p"), password = Values(After(command, "--env-file"))["SHARPER_DB_PASSWORD"];
                if (Passwords.TryGetValue(project, out var made) && made != password)
                    return new(1, "FATAL: password authentication failed for user \"evesharper\"");
                Passwords[project] = password;
                return Ok;
            }
            if (Is(command, "compose") && command.Arguments.Contains("down") && command.Arguments.Contains("--volumes")) Passwords.Remove(After(command, "-p"));
            return DockerReplies()(command);
        });
        static string After(Command command, string option) => command.Arguments[command.Arguments.ToList().IndexOf(option) + 1];
        static Dictionary<string, string> Values(string env) => File.Exists(env) ? SharperReads(env) : [];
    }

    // sharper.env as Sharper's ReadEnv reads it: the raw text after '=', quotes and all, the last line of a name winning.
    static Dictionary<string, string> SharperReads(string env) =>
        File.ReadAllLines(env).Where(line => line.Length > 0 && line[0] != '#' && line.Contains('='))
            .GroupBy(line => line[..line.IndexOf('=')]).ToDictionary(group => group.Key, group => group.Last()[(group.Last().IndexOf('=') + 1)..], StringComparer.Ordinal);

    // The project a Compose command runs under.
    static string ProjectOf(Command command) => command.Arguments.ToList().IndexOf("-p") is int at and >= 0 ? command.Arguments[at + 1] : "";

    [SupportedOSPlatform("windows")]
    static (PlayerWorld World, FakeRunner Runner, string WorldFolder) ProjectWorld(string install, string source, Volumes volumes)
    {
        PlayerWorld.Claim(install);
        string world = Directory.CreateDirectory(Path.Combine(install, "world")).FullName;
        File.WriteAllBytes(Path.Combine(world, "static.evescache"), [7]);
        var runner = volumes.Runner();
        var player = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        player.SetSource(SharperSource.Local(source));
        return (player, runner, world);
    }

    // A world's database is its own: a new world gets a Compose project name of its own, recorded before world-setup runs,
    // so it never meets a leftover database volume of an earlier install at the same path. The leftover is not deleted.
    [SupportedOSPlatform("windows")]
    internal static async Task WorldProjects(string root)
    {
        string source = Path.Combine(root, "source");
        foreach (var file in Tree) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, file))!); File.WriteAllText(Path.Combine(source, file), ""); }
        var unique = new System.Text.RegularExpressions.Regex("^sharper-world-[0-9a-f]{8}$");

        // A fresh install where an earlier, deleted install left its database volume under the path's name.
        var volumes = new Volumes();
        string fresh = Path.Combine(root, "fresh"), leftover = ComposeStack.ProjectFor(Path.Combine(fresh, "world"));
        volumes.Passwords[leftover] = "the deleted install's password";
        var (world, runner, folder) = ProjectWorld(fresh, source, volumes);
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        var record = WorldProject.Read(folder);
        Check(record is { } made && unique.IsMatch(made.Project) && made.Project != leftover && made.MadeIn == folder && world.Env?.Project == made.Project &&
            volumes.Passwords.ContainsKey(made.Project), "A fresh install gets a database of its own, under a new name, not the leftover one of its path.");
        Check(volumes.RecordAtSetup is [{ } atSetup] && atSetup == record && runner.Ran.Where(c => Is(c, "compose") && !c.Arguments.Contains("version")).All(c => ProjectOf(c) == record!.Project),
            "The name is recorded before world-setup runs, and every Compose command uses it.");
        Check(volumes.Passwords[leftover] == "the deleted install's password", "The leftover database is not deleted.");

        // Removing the uniquely named world's server alone takes its containers down; removing its data removes its volume.
        runner.Ran.Clear();
        await world.Remove(SetupRemoval.Parts.Server, default);
        int down = runner.Ran.FindIndex(c => Is(c, "compose") && c.Arguments.Contains("down"));
        Check(down >= 0 && !runner.Ran[down].Arguments.Contains("--volumes") && ProjectOf(runner.Ran[down]) == record!.Project &&
            runner.Ran.FindIndex(c => Line(c) == "image rm evesharper/sharper:local") > down && volumes.Passwords.ContainsKey(record.Project),
            "Removing the server alone takes the world's containers down before its image and keeps the database volume.");
        await world.Remove(SetupRemoval.Parts.Database, default);
        Check(!volumes.Passwords.ContainsKey(record!.Project) && volumes.Passwords.ContainsKey(leftover) && !Directory.Exists(folder),
            "Removing a uniquely named world's data removes its own volume and only that.");

        // A world set up to the end before the record keeps its name and its database.
        volumes = new Volumes();
        string done = Path.Combine(root, "done"), doneWorld = Path.Combine(done, "world"), kept = ComposeStack.ProjectFor(doneWorld);
        PlayerWorld.Claim(done);
        WriteEnv(doneWorld, "local", kept);
        File.WriteAllText(Path.Combine(done, SetupRemoval.ReadyFile), kept);
        volumes.Passwords[kept] = "secret";
        (world, runner, folder) = ProjectWorld(done, source, volumes);
        Check(world.Env?.Project == kept && WorldProject.Read(folder) == new WorldProject(kept, folder),
            "A world set up before the record keeps its name, recorded as made in its folder.");
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        Check(volumes.Passwords.Count == 1 && volumes.Passwords[kept] == "secret" && world.Env?.Project == kept,
            "Setting it up again uses its own database.");

        // A world whose setup never finished (the owner's folder: world-setup wrote a new password, the leftover volume
        // refused it) gets a new name on the next try, keeps its password and never touches the leftover.
        volumes = new Volumes();
        string unfinished = Path.Combine(root, "unfinished"), unfinishedWorld = Path.Combine(unfinished, "world");
        leftover = ComposeStack.ProjectFor(unfinishedWorld);
        PlayerWorld.Claim(unfinished);
        WriteEnv(unfinishedWorld, "local", leftover);
        volumes.Passwords[leftover] = "the deleted install's password";
        (world, runner, folder) = ProjectWorld(unfinished, source, volumes);
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        Check(WorldProject.Read(folder) is { } renamed && unique.IsMatch(renamed.Project) && world.Env?.Project == renamed.Project &&
            volumes.Passwords.GetValueOrDefault(renamed.Project) == "secret" && File.Exists(Path.Combine(unfinished, SetupRemoval.ReadyFile)),
            "An unfinished world is set up under a new name with the password its sharper.env holds.");
        Check(volumes.Passwords[leftover] == "the deleted install's password" && !runner.Ran.Any(c => c.Arguments.Contains(leftover)),
            "No command runs on the leftover database's project.");

        // Copied: the original still holds the world. The copy gets a name of its own and is set up again.
        volumes = new Volumes();
        string original = Path.Combine(root, "original"), copy = Path.Combine(root, "copy"), moved = Path.Combine(root, "moved");
        (world, _, folder) = ProjectWorld(original, source, volumes);
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        string first = WorldProject.Read(folder)!.Project;
        CopyFolder(original, copy);
        var (copied, copyRunner, copyFolder) = ProjectWorld(copy, source, volumes);
        Check(copied.Env is { } copyEnv && unique.IsMatch(copyEnv.Project) && copyEnv.Project != first && copyEnv.World == copyFolder &&
            WorldProject.Read(copyFolder) == new WorldProject(copyEnv.Project, copyFolder) && !copied.Configured && world.Env?.Project == first,
            "A copied world gets a name of its own and is set up again; the original keeps its own.");
        Check(SharperReads(Path.Combine(copyFolder, "sharper.env")) is var copyReads && copyReads["COMPOSE_PROJECT_NAME"] == copied.Env!.Project &&
            copyReads["SHARPER_WORLD"] == "'" + copyFolder + "'",
            "The rewritten sharper.env reads to Sharper as it writes it: the project name bare, the world folder in single quotes.");
        await copied.Remove(SetupRemoval.Parts.Database, default);
        Check(volumes.Passwords.ContainsKey(first) && !copyRunner.Ran.Any(c => c.Arguments.Contains(first)), "Removing the copy's data never touches the original's database.");

        // Moved: the original folder is gone, then holds a new install of its own. The moved world keeps its name and its
        // database, which is not deleted from here.
        Directory.Move(original, moved);
        var (movedWorld, movedRunner, movedFolder) = ProjectWorld(moved, source, volumes);
        Check(movedWorld.Env is { } movedEnv && movedEnv.Project == first && movedEnv.World == movedFolder && movedWorld.Configured,
            "A moved world keeps its name and stays set up, now mounting the folder it is in.");
        (world, _, _) = ProjectWorld(original, source, volumes);
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        Check(WorldProject.Read(Path.Combine(original, "world"))?.Project is { } again && again != first &&
            new PlayerWorld(moved, new Progress<string>(), null, movedRunner, Engine(movedRunner)).Env?.Project == first,
            "A new install where the moved world was made gets its own name and leaves the moved world its name.");
        await Throws<InvalidOperationException>(() => movedWorld.Remove(SetupRemoval.Parts.Database, default), "A moved world's database is not deleted from here.", "moved here");
        Check(volumes.Passwords.ContainsKey(first) && !movedRunner.Ran.Any(c => c.Arguments.Contains("down")), "The refusal comes before anything is removed.");

        // The owner's folder: an earlier launcher quoted the project name it wrote, which Sharper reads with the quotes
        // and so refused its own project. The next setup puts the line back as Sharper writes it and changes nothing else.
        volumes = new Volumes();
        string quoted = Path.Combine(root, "quoted");
        (world, _, folder) = ProjectWorld(quoted, source, volumes);
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        string own = WorldProject.Read(folder)!.Project, envFile = Path.Combine(folder, "sharper.env");
        File.WriteAllText(envFile, File.ReadAllText(envFile).Replace($"COMPOSE_PROJECT_NAME={own}\n", $"COMPOSE_PROJECT_NAME='{own}'\n"));
        var before = File.ReadAllLines(envFile);
        Check(before.Contains($"COMPOSE_PROJECT_NAME='{own}'"), "The quoted folder holds the project name in quotes, as the earlier launcher wrote it.");
        (world, _, _) = ProjectWorld(quoted, source, volumes);
        Check(world.Env?.Project == own && File.ReadAllLines(envFile) is var after && SharperReads(envFile)["COMPOSE_PROJECT_NAME"] == own &&
            WorldProject.Read(folder)!.Project == own && after.Length == before.Length &&
            after.Zip(before).All(pair => pair.First == pair.Second || pair == ($"COMPOSE_PROJECT_NAME={own}", $"COMPOSE_PROJECT_NAME='{own}'")),
            "A quoted project name is put back as Sharper writes it on the launcher's next look at the world, and no other line changes.");
        await world.SetupWorld(WorldMode.Local("127.0.0.3"), default);
        Check(SharperReads(envFile)["COMPOSE_PROJECT_NAME"] == own && volumes.Passwords.Count == 1, "world-setup then keeps the world's own project and database.");
    }

    static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
