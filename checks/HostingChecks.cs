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
        Console.WriteLine("Passed Docker, source, Compose, tools, start-client, client set and world command checks.");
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

    // ----- Client start (Sharper's start-client) -----

    // What Sharper's start-client --dry-run prints for this client and route (IsolatedClient's dry run).
    static string PlanText(string client, ClientRoute route)
    {
        string bin = Path.Combine(client, "tq", "bin64");
        var text = new StringBuilder();
        text.Append($"Program: {Path.Combine(bin, "exefile.exe")}\r\nFolder: {bin}\r\nArgument: /settingsprofile=EveSharper\r\n");
        text.Append("Container: EveSharper.Client.0123456789ABCDEF01234567 S-1-15-2-1-2-3-4-5-6-7\r\nCapabilities: none\r\n");
        text.Append("Job: ends every process in it when start-client ends\r\n");
        text.Append($"Read: {client} (kept for later starts until start-client --revoke)\r\nWrite: {Path.Combine(client, "tq", "cache")} (low integrity)\r\n");
        text.Append("Relay: dotnet.exe EveSharper.Tools.dll client-relay\r\n");
        foreach (var (port, target) in route.Forwards()) text.Append($"Forward: 127.0.0.1:{port} -> {target}\r\n");
        return text.ToString();
    }

    static string Without(string text, string start) =>
        string.Join("\r\n", text.Split("\r\n").Where(line => !line.StartsWith(start, StringComparison.Ordinal)));

    static string Tool(Command command) => command.Arguments[1] + (command.Arguments.Contains("--dry-run") ? " --dry-run" : "");

    // Sharper's tools for one client folder: a dry run prints the plan, a start prints the started line and runs until
    // the player closes that client (its entry in Clients) or the launcher ends start-client (cancellation).
    internal sealed class ClientRunner(string client, ClientRoute route) : ICommandRunner
    {
        internal readonly List<Command> Ran = [];
        internal readonly List<TaskCompletionSource> Clients = [];
        internal int CheckFailures;

        public async Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null)
        {
            lock (Ran) Ran.Add(command);
            string tool = command.Arguments[1];
            if (tool == "start-client" && command.Arguments.Contains("--dry-run")) return new(0, PlanText(client, route));
            if (tool == "start-client" && !command.Arguments.Contains("--revoke"))
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (Clients) Clients.Add(closed);
                line?.Invoke("Granting the client's AppContainer read on the client folder…");
                line?.Invoke($"Started the EVE client (process {int.MaxValue}) in its AppContainer for the world.");
                await closed.Task.WaitAsync(token);
                return new(0, "The EVE client exited.");
            }
            if (tool == "check-dev-client" && CheckFailures-- > 0) return new(1, "tq/start.ini differs from build 3724492's own file.");
            return Ok;
        }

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
        foreach (var file in new[] { "support-v1/dotnet/dotnet.exe", NativeTools.Folder + "/EveSharper.Tools.dll" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file))!);
            File.WriteAllText(Path.Combine(root, file), "");
        }
        return client;
    }

    static async Task Launch(string root)
    {
        await Plans(Path.Combine(root, "plans"));
        await ToolCommands(Directory.CreateDirectory(Path.Combine(root, "tools")).FullName);
        await Sessions(Path.Combine(root, "sessions"));
        await Clients(Directory.CreateDirectory(Path.Combine(root, "clients")).FullName);
        if (OperatingSystem.IsWindows()) OldInstall(Path.Combine(root, "old-install"));
        await Throws<System.Text.Json.JsonException>(() => Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<WorldSharing>("""{"Address":"127.0.0.1"}""")),
            "A saved sharing choice without its TLS choice is refused.");
        await Throws<InvalidDataException>(() => { new WorldMode("local", "127.0.0.1").Validate(); return Task.CompletedTask; },
            "A local world never listens on 127.0.0.1, which start-client's relay holds.");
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
        Check(tools.StartClient(client, ClientRoute.Listener(new WorldConnectionLink("play.example", 26000, true, pin)), []).Arguments
            .SequenceEqual([tools.Dll, "start-client", client, "--remote", "play.example:26000", "--tls", "--pin", pin]), "start-client to a pinned listener.");
        Check(tools.StartClient(client, ClientRoute.Listener(new WorldConnectionLink("[fd00::5]", 26000, false, null)), []).Arguments
            .SequenceEqual([tools.Dll, "start-client", client, "--remote", "[fd00::5]:26000"]), "start-client to a plaintext IPv6 listener.");
        await tools.ConfigureClient(client, true, default);
        await tools.Revoke(client, default);
        Check(runner.Ran[0].Arguments.SequenceEqual([tools.Dll, "configure-client", client, "--remote"]) &&
            runner.Ran[1].Arguments.SequenceEqual([tools.Dll, "start-client", client, "--revoke"]), "configure-client --remote and start-client --revoke command lines.");

        var planner = new FakeRunner(command => new(0, PlanText(client, local)));
        var plan = await new NativeTools(planner, dotnet, root).Plan(client, local, [], default);
        Check(planner.Ran.Single().Arguments.Contains("--dry-run") && plan.Forwards.Count == 5, "Plan runs the dry run and checks it.");
        var elsewhere = new FakeRunner(_ => new(0, PlanText(client, ClientRoute.Local("127.0.0.3"))));
        await Throws<InvalidDataException>(() => new NativeTools(elsewhere, dotnet, root).Plan(client, local, [], default), "Plan refuses a dry run to another world.");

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
        await Throws<InvalidDataException>(() => NativeTools.Build(empty, sdk, source, output, new Progress<string>(), default), "A build without the tools is refused.");
        Check(File.ReadAllText(Path.Combine(output, "EveSharper.Tools.dll")) == "old", "A failed build keeps the tools in place.");
        var building = new FakeRunner(command =>
        {
            string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(to);
            File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), "new");
            return Ok;
        });
        await NativeTools.Build(building, sdk, source, output, new Progress<string>(), default);
        Check(File.ReadAllText(Path.Combine(output, "EveSharper.Tools.dll")) == "new" &&
            Directory.GetDirectories(root).All(d => !Path.GetFileName(d).StartsWith(NativeTools.Folder + ".", StringComparison.Ordinal)),
            "A finished build replaces the tools and leaves no temporary folders.");
    }

    static async Task Sessions(string client)
    {
        var local = ClientRoute.Local(WorldMode.LocalAddress);
        var tools = new NativeTools(new FakeRunner(_ => Ok), "dotnet.exe", Path.GetDirectoryName(client)!);
        var command = tools.StartClient(client, local, []);
        string program = Path.Combine(client, "tq", "bin64", "exefile.exe");
        var runner = new ClientRunner(client, local);
        var lines = new List<string>();
        var session = await ClientSession.Start(runner, command, program, new SyncProgress(lines), default, closeLimit: TimeSpan.FromMilliseconds(100));
        Check(!session.Completion.IsCompleted && lines.Any(l => l.StartsWith(ClientSession.StartedLine, StringComparison.Ordinal)),
            "Start returns once start-client says the client started, while start-client still runs.");
        await session.Close();
        Check(session.Completion.IsCompleted, "Close ends start-client (and with its job, the client) when the client is still open after the limit.");

        var closing = await ClientSession.Start(runner, command, program, new Progress<string>(), default);
        runner.Clients[^1].SetResult();
        await closing.Completion;

        await Throws<IOException>(() => ClientSession.Start(new FakeRunner(_ => new(3, "Ports 5222, 26000 must be free on 127.0.0.1.")), command, program,
            new Progress<string>(), default), "A start-client that fails before the client starts reports its own reason.", "must be free");
        await Throws<IOException>(() => ClientSession.Start(new FakeRunner(_ => Ok), command, program, new Progress<string>(), default),
            "A start-client that ends without starting the client is reported.", "ended before the EVE client started");
    }

    sealed class SyncProgress(List<string> lines) : IProgress<string>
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
        var otherRunner = new ClientRunner(client, route);
        var other = new PlayerWorld(install, new Progress<string>(), null, otherRunner, docker);
        await other.Join(link, default);
        Check(otherRunner.Ran.Select(Tool).SequenceEqual(["start-client --dry-run", "start-client"]),
            "A connect from another launcher process to the same world opens its own start-client without configuring the client.");
        var third = new PlayerWorld(install, new Progress<string>(), null, new ClientRunner(client, route), docker);
        await Throws<InvalidOperationException>(() => third.Join(new WorldConnectionLink("elsewhere.example", 26000, true, null), default),
            "A connect from another process to another world is refused.", "another world");
        await Throws<IOException>(() => third.RestoreClient(default), "Other actions wait while EVE is open.", SetupRemoval.ClientsOpenMessage);
        await Throws<IOException>(() => Task.FromResult(SetupRemoval.Remove(install, SetupRemoval.Parts.Client)), "Removal waits while EVE is open.", SetupRemoval.ClientsOpenMessage);
        await Throws<InvalidOperationException>(() => third.Remove(SetupRemoval.Parts.Client, default), "Removing the client waits while EVE is open.", "Close EVE");

        var all = world.ClientCompletion!;
        runner.Clients[0].SetResult();
        await first.Completion;
        Check(!all.IsCompleted && world.ClientsOpen, "Closing one client keeps the others.");
        runner.Clients[1].SetResult();
        await all;
        Check(!world.ClientsOpen && world.ClientCompletion == null, "The set ends when its last client closes.");
        await Throws<IOException>(() => third.RestoreClient(default), "The other process's client still holds the folder.", SetupRemoval.ClientsOpenMessage);
        otherRunner.Clients[0].SetResult();
        await other.ClientCompletion!;
        await third.RestoreClient(default);

        // With nothing open, the next connect prepares the client again.
        runner.Ran.Clear();
        await world.Join(link, default);
        Check(Tool(runner.Ran[0]) == "configure-client", "A new set configures the client again.");
        runner.Clients[^1].SetResult();
        await world.ClientCompletion!;
    }

    [DllImport("userenv", CharSet = CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32")] static extern IntPtr FreeSid(IntPtr sid);

    // An install folder whose client an earlier launcher ran in its own AppContainer: the grants go, once.
    [SupportedOSPlatform("windows")]
    static void OldInstall(string root)
    {
        string client = FakeInstall(root), tq = Path.Combine(client, "tq"), runtime = Path.Combine(root, "support-v1", "dotnet");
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
