using System.IO.Compression;
using System.Net;
using System.Text;
using EveSharper.Launcher;

// Docker, Sharper's source, the Compose command lines and the launch plan, all against fakes: nothing here runs Docker.
internal static class HostingChecks
{
    internal sealed class FakeRunner(Func<Command, CommandResult> reply) : ICommandRunner
    {
        internal readonly List<Command> Ran = [];
        internal readonly List<Command> Launched = [];
        public Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null)
        {
            Ran.Add(command);
            return Task.FromResult(reply(command));
        }
        public void Launch(Command command) => Launched.Add(command);
    }

    static readonly CommandResult Ok = new(0, "ok"), Failed = new(1, "error");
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
        Console.WriteLine("Passed Docker, source, Compose, launch plan and world command checks.");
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
        return Ok;
    };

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
        await Throws<IOException>(() => Engine(failing).Install(default), "A failed winget install is reported.", "exit 1603");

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

    static async Task Source(string root)
    {
        var source = SharperSource.GitHub("rrfarmer/EveSharper", "feature/dedicated-server-setup");
        Check(source.Archive.ToString() == "https://codeload.github.com/rrfarmer/EveSharper/zip/feature/dedicated-server-setup", "Archive URL for a branch.");
        Check(SharperSource.Default.Archive.ToString() == "https://codeload.github.com/rrfarmer/EveSharper/zip/main", "Default source is rrfarmer/EveSharper main.");
        foreach (var (repository, reference) in new[] { ("rrfarmer", "main"), ("a/b/c", "main"), ("../x", "main"), ("o/r", "../main"), ("o/r", "a//b"), ("o/r", "a b"), ("o/r", "x?y") })
            await Throws<InvalidDataException>(() => Task.FromResult(SharperSource.GitHub(repository, reference)), $"Refuse {repository} at {reference}.");

        byte[] good = Zip(Tree.Select(f => "EveSharper-main/" + f).ToArray());
        byte[] reply = good;
        var handler = new Archives(uri => uri.AbsolutePath.Contains("/missing/")
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(reply) });
        using var http = new HttpClient(handler);
        var progress = new Progress<string>();
        string fetched = await SharperSource.Default.Fetch(root, http, progress, default);
        Check(fetched == Path.Combine(root, SharperSource.FetchedFolder) && File.Exists(Path.Combine(fetched, "compose.yaml")), "Fetch unpacks the tree.");
        Check(SharperSource.Default.Current(root) == fetched, "A fetched tree is the current source.");
        Check(handler.Requested.Single().Host == "codeload.github.com", "Fetch downloads from codeload.");

        reply = Zip(Tree.Select(f => "EveSharper-main/" + f).Concat(["EveSharper-main/NEW"]).ToArray());
        await SharperSource.Default.Fetch(root, http, progress, default);
        Check(File.Exists(Path.Combine(fetched, "NEW")) && Directory.GetDirectories(root).Length == 1, "A new fetch replaces the tree and leaves no temp folders.");

        foreach (var bad in new[] { Zip(Tree.Select(f => "a/" + f).Concat(["b/x"]).ToArray()), Zip(Tree.Select(f => "a/" + f).Skip(1).ToArray()), Zip("../escape/compose.yaml") })
        {
            reply = bad;
            await Throws<Exception>(() => SharperSource.Default.Fetch(root, http, progress, default), "Refuse a malformed source archive.");
            Check(File.Exists(Path.Combine(fetched, "NEW")) && Directory.GetDirectories(root).Length == 1 && !File.Exists(Path.Combine(root, "escape", "compose.yaml")),
                "A refused archive keeps the previous tree.");
        }
        await Throws<IOException>(() => SharperSource.GitHub("rrfarmer/missing", null).Fetch(root, http, progress, default),
            "A 404 says the repository may be private and names the local folder option.", "source set --folder");

        string local = Path.Combine(root, "local-tree");
        await Throws<InvalidDataException>(() => SharperSource.Local(local).Fetch(root, http, progress, default), "A local folder without Compose files is refused.");
        foreach (var file in Tree) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, file))!); File.WriteAllText(Path.Combine(local, file), ""); }
        var chosen = SharperSource.Local(local);
        Check(await chosen.Fetch(root, http, progress, default) == local && handler.Requested.Count == 6, "A local folder is used in place without a download.");
        string world = Path.Combine(root, "settings-root");
        chosen.Save(world);
        Check(SharperSource.Load(world) == chosen && SharperSource.Load(Path.Combine(root, "none")) == SharperSource.Default, "The source choice is saved per install folder.");
    }

    // ----- Compose -----

    internal static void WriteEnv(string world, string mode, string project = "sharper-world-abc123")
    {
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "sharper.env"), $"""
            # written by world-setup
            COMPOSE_PROJECT_NAME='{project}'
            SHARPER_MODE={mode}
            SHARPER_BIND='127.0.0.3'
            SHARPER_DB_PASSWORD='secret'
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
        Check(env == new SharperEnv("sharper-world-abc123", "local", "127.0.0.3", "evesharper://play.example:26000?tls=on&pin=" + new string('A', 64), "26000"), "sharper.env is parsed with quotes removed.");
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

    // ----- Launch plan -----

    static async Task Launch(string root)
    {
        string client = Path.Combine(root, "client"), bin = Path.Combine(client, "tq", "bin64");
        string plan = $"Program: {Path.Combine(bin, "exefile.exe")}\r\nFolder: {bin}\r\nArgument: /settingsprofile=EveSharper\r\nArgument: /LUA:OFF\r\n" +
            "Set: EVE_PUBLIC_GATEWAY_ADDRESS=127.0.0.1:26003\r\nSet: NO_PROXY=127.0.0.1,localhost\r\nUnset: HTTPS_PROXY\r\nnoise line\r\n";
        var parsed = ClientLaunch.Parse(plan);
        Check(parsed.Program == Path.Combine(bin, "exefile.exe") && parsed.Folder == bin && parsed.Arguments.SequenceEqual(["/settingsprofile=EveSharper", "/LUA:OFF"]) &&
            parsed.Environment["NO_PROXY"] == "127.0.0.1,localhost" && parsed.Environment.ContainsKey("HTTPS_PROXY") && parsed.Environment["HTTPS_PROXY"] == null,
            "start-client --dry-run output is parsed.");
        parsed.CheckIn(client);
        await Throws<InvalidDataException>(() => Task.FromResult(ClientLaunch.Parse("Folder: x\nArgument: y\n")), "A plan without a program is refused.");
        foreach (var outside in new[] { parsed with { Program = Path.Combine(root, "evil.exe") }, parsed with { Folder = root },
            parsed with { Program = Path.Combine(bin, "..", "..", "..", "other", "tq", "bin64", "exefile.exe") } })
            await Throws<InvalidDataException>(() => { outside.CheckIn(client); return Task.CompletedTask; }, "A plan outside this world's client is refused.");

        var runner = new FakeRunner(_ => new(0, plan));
        var tools = new NativeTools(runner, Path.Combine(root, "support", "dotnet", "dotnet.exe"), Path.Combine(root, NativeTools.Folder));
        await tools.StartPlan(client, ["/windowed"], default);
        var call = runner.Ran.Single();
        Check(call.Arguments.SequenceEqual([tools.Dll, "start-client", client, "--dry-run", "--", "/windowed"]) &&
            call.Environment["DOTNET_ROOT"] == Path.Combine(root, "support", "dotnet"), "start-client runs natively in dry-run mode with the bundled runtime.");
        var elsewhere = new FakeRunner(_ => new(0, plan.Replace(bin, Path.Combine(root, "other"))));
        await Throws<InvalidDataException>(() => new NativeTools(elsewhere, "dotnet", root).StartPlan(client, [], default), "StartPlan refuses a plan outside the client.");
        Check(string.Join(' ', NativeTools.LocalClientOptions("Placebo")) == "--server 127.0.0.1 --crypto Placebo --chat-tls off", "configure-client points at the relay.");
    }

    // ----- World -----

    static async Task World(string root)
    {
        var accounts = PlayerWorld.ParseAccounts("Accounts for pilot@localhost.invalid:\n1 alpha GM=False disabled=False\n2 beta_2 GM=True disabled=True\r\n");
        Check(accounts.Length == 2 && accounts[0] == new WorldAccount("alpha", false, null) && accounts[1].Username == "beta_2" && accounts[1].IsDisabled,
            "list-eve-accounts output is parsed.");

        string old = Directory.CreateDirectory(Path.Combine(root, "package-era")).FullName;
        File.WriteAllText(Path.Combine(old, SetupRemoval.MarkerFile), "EveSharper world 1");
        await Throws<IOException>(() => { PlayerWorld.InspectFolder(old); return Task.CompletedTask; }, "A package-era world is refused and kept.", "Docker Compose");

        // A set-up world whose data is removed: the database volume goes first, through down --volumes, then the files.
        string install = Path.Combine(root, "install"), source = Path.Combine(root, "source");
        foreach (var file in Tree) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, file))!); File.WriteAllText(Path.Combine(source, file), ""); }
        PlayerWorld.Claim(install);
        WriteEnv(Path.Combine(install, "world"), "local");
        File.WriteAllText(Path.Combine(install, SetupRemoval.ReadyFile), "sharper-world-abc123");
        var runner = new FakeRunner(command => Is(command, "compose") && command.Arguments.Contains("ps") ? new(0, "") : DockerReplies()(command));
        var world = new PlayerWorld(install, new Progress<string>(), null, runner, Engine(runner));
        world.SetSource(SharperSource.Local(source));
        await world.ApplyMode(WorldMode.Local("127.0.0.3"), default);
        Check(runner.Ran.Count == 0, "An unchanged sharing choice does not run world setup again.");
        string worldFolder = Path.Combine(install, "world"), cert = Path.Combine(root, "cert.pem"), key = Path.Combine(root, "key.pem");
        WriteEnv(worldFolder, "remote");
        File.WriteAllText(cert, "certificate"); File.WriteAllText(key, "key");
        File.Copy(cert, Path.Combine(worldFolder, PlayerWorld.SuppliedCertificate)); File.Copy(key, Path.Combine(worldFolder, PlayerWorld.SuppliedKey));
        var shared = new WorldMode("remote-tls", "127.0.0.3", "play.example", 26000, cert, key);
        await world.ApplyMode(shared, default);
        Check(runner.Ran.Count == 0, "The same shared world with the same certificate does not run world setup again.");
        File.WriteAllText(cert, "renewed certificate");
        await Throws<InvalidOperationException>(() => world.ApplyMode(shared, default), "A newly chosen certificate runs world setup again.", "static.evescache");
        WriteEnv(worldFolder, "local");
        await world.Remove(SetupRemoval.Parts.Server, default);
        Check(runner.Ran.All(c => !c.Arguments.Contains("--volumes")) && runner.Ran.Any(c => Line(c) == "image rm evesharper/sharper:local") &&
            File.Exists(Path.Combine(install, "world", "sharper.env")), "Removing the setup keeps the world's database.");
        runner.Ran.Clear();
        await world.Remove(SetupRemoval.Parts.Database, default);
        Check(runner.Ran.Count(c => c.Arguments.Contains("--volumes")) == 1 && !Directory.Exists(Path.Combine(install, "world")),
            "Removing the world's data removes its volume and its folder.");
    }
}
