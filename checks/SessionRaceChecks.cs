using System.Runtime.Versioning;
using EveSharper.Launcher;

// The launcher session and the world's start, stop and status when they meet: several launchers on one world folder (the
// window's pages, a command line) whose Docker calls really run side by side. The fake Docker keeps the containers' state
// and takes its time, as Docker does: a session start and a world start that do not take turns collide on it.
internal static partial class HostingChecks
{
    // Docker as the session and the world's start meet it: the world's database, its Sharper container and the session's
    // idle Tools container. Every call takes a little time on a thread of its own; the Tools start and the world's start
    // can be held open by a gate, so another launcher's call runs while they do.
    sealed class OverlapDocker : ICommandRunner
    {
        readonly object gate = new();
        readonly List<(string Edge, string Line)> events = [];
        internal bool ServerUp, DatabaseUp, ToolsUp, ToolsNamed, FailUp;
        internal TaskCompletionSource ToolsGate = Open(), UpGate = Open(), ListGate = Open();
        internal TaskCompletionSource ToolsBegan = new(TaskCreationOptions.RunContinuationsAsynchronously),
            UpBegan = new(TaskCreationOptions.RunContinuationsAsynchronously), ListBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<string> accounts = ["pilot"];

        static TaskCompletionSource Open()
        {
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            open.SetResult();
            return open;
        }

        internal void Reset()
        {
            lock (gate)
            {
                ServerUp = DatabaseUp = ToolsUp = ToolsNamed = FailUp = false;
                ToolsGate = Open(); UpGate = Open(); ListGate = Open();
                ToolsBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                UpBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ListBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                events.Clear();
            }
        }

        internal List<(string Edge, string Line)> Events { get { lock (gate) return [.. events]; } }
        internal int Count(Func<string, bool> what) { lock (gate) return events.Count(e => e.Edge == "begin" && what(e.Line)); }

        internal static bool StartsTools(string line) => line.StartsWith("compose", StringComparison.Ordinal) && line.Contains(" run ", StringComparison.Ordinal) && line.EndsWith("infinity", StringComparison.Ordinal);
        internal static bool Up(string line) => line.StartsWith("compose", StringComparison.Ordinal) && line.Contains(" up ", StringComparison.Ordinal);
        internal static bool StopsDatabase(string line) => line.StartsWith("compose", StringComparison.Ordinal) && line.EndsWith(" stop db", StringComparison.Ordinal);
        internal static bool RemovesTools(string line) => line.StartsWith("rm -f ", StringComparison.Ordinal);

        void Mark(string edge, string line) { lock (gate) events.Add((edge, line)); }

        public async Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
            Action<string>? error = null)
        {
            string text = Line(command);
            Mark("begin", text);
            await Task.Delay(5, CancellationToken.None);
            var result = await Reply(command, text);
            Mark("end", text);
            return result;
        }

        async Task<CommandResult> Reply(Command command, string text)
        {
            string project = command.Arguments.FirstOrDefault(a => a.StartsWith(ProjectLabel, StringComparison.Ordinal))?[ProjectLabel.Length..] ?? "";
            if (Is(command, "compose") && command.Arguments.Contains("ps"))
                lock (gate)
                    return new(0, (ToolsUp ? """{"Service":"sharper","State":"running","Labels":"com.docker.compose.oneoff=True,com.docker.compose.service=sharper"}""" + "\n" : "") +
                        (DatabaseUp ? """{"Service":"db","State":"running","Health":"healthy","Labels":"com.docker.compose.oneoff=False"}""" + "\n" : "") +
                        (ServerUp ? """{"Service":"sharper","State":"running","Health":"healthy","Labels":"com.docker.compose.oneoff=False"}""" : ""));
            if (Is(command, "ps") && command.Arguments.Contains("--filter"))
                lock (gate)
                    return new(0, "") { StandardOutput = (DatabaseUp ? $"{project}-db-1 db False\n" : "") + (ServerUp ? $"{project}-sharper-1 sharper False\n" : "") +
                        (ToolsUp ? $"{project}-launcher-tools sharper True\n" : "") };
            if (Is(command, "rm", "-f")) { lock (gate) ToolsUp = ToolsNamed = false; return Ok; }
            if (StopsDatabase(text)) { lock (gate) DatabaseUp = false; return Ok; }
            if (Is(command, "compose") && command.Arguments.Contains("down")) { lock (gate) ServerUp = DatabaseUp = false; return Ok; }
            if (StartsTools(text))
            {
                string name = command.Arguments[command.Arguments.ToList().IndexOf("--name") + 1];
                lock (gate)
                {
                    if (ToolsNamed) return new(125, $"Error response from daemon: Conflict. The container name \"/{name}\" is already in use by container \"0123abcd\".");
                    ToolsNamed = true;
                }
                ToolsBegan.TrySetResult();
                await ToolsGate.Task;
                await Task.Delay(150, CancellationToken.None);
                lock (gate)
                {
                    if (!ToolsNamed) return new(1, $"Error response from daemon: No such container: {name}");
                    ToolsUp = DatabaseUp = true;
                }
                return new(0, name);
            }
            if (Up(text))
            {
                lock (gate) { DatabaseUp = true; ServerUp = false; }
                UpBegan.TrySetResult();
                await UpGate.Task;
                await Task.Delay(150, CancellationToken.None);
                lock (gate)
                {
                    if (FailUp || !DatabaseUp)
                        return new(1, $"#12 [sharper 4/9] RUN dotnet restore\n Container {project}-db-1 Started\ndependency failed to start: container {project}-db-1 exited (0)");
                    ServerUp = true;
                }
                return Ok;
            }
            if (command.Arguments.Contains("list-eve-accounts"))
            {
                bool inTools;
                lock (gate) inTools = ToolsUp && !ServerUp;
                ListBegan.TrySetResult();
                await ListGate.Task;
                lock (gate)
                {
                    // A command whose Tools container is removed while it runs is killed, as docker exec's is.
                    if (inTools && !ToolsUp) return new(137, "");
                    return new(0, "") { StandardOutput = string.Concat(accounts.Select((name, at) => $"{at + 1} {name} disabled=False\n")) };
                }
            }
            return DockerReplies()(command);
        }

        public void Launch(Command command) { }
    }

    // Where an event sits in the fake Docker's history: its first match from a position on, or -1.
    static int At(List<(string Edge, string Line)> events, string edge, Func<string, bool> what, int from = 0)
    {
        for (int at = from; at < events.Count; at++) if (events[at].Edge == edge && what(events[at].Line)) return at;
        return -1;
    }

    [SupportedOSPlatform("windows")]
    static async Task SessionRaces(string install, string source)
    {
        var docker = new OverlapDocker();
        PlayerWorld World() => new(install, new Progress<string>(), null, docker, new DockerEngine(docker, _ => false, (_, _) => Task.CompletedTask, new Progress<string>()));
        var window = World();
        window.SetSource(SharperSource.Local(source));
        var command = World();
        static async Task Within(Task task, string what)
        {
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))) != task) throw new Exception("Timed out: " + what);
            await task;
        }
        async Task Clear()
        {
            await window.EndSession();
            await command.EndSession();
            docker.Reset();
        }
        // The command line knows the world's accounts already, so its world start goes straight to Compose.
        await command.ReadRoster(default);
        await Clear();

        // Two launchers open on the world at the same moment: one Tools container starts, the other launcher takes it over.
        var first = World();
        var second = World();
        await Within(Task.WhenAll(Task.Run(first.OpenSession), Task.Run(second.OpenSession)), "two sessions open");
        WorldAccount[][]? lists = null;
        try { lists = await Task.WhenAll(first.ReadRoster(default), second.ReadRoster(default)); }
        catch (Exception) { }
        Check(docker.Count(OverlapDocker.StartsTools) == 1 && docker.ToolsUp && lists != null && lists.All(l => l.Select(a => a.Username).SequenceEqual(["pilot"])),
            "Two launchers opening on one world at the same moment start one Tools container, and both list the accounts in it.");

        // A launcher session's idle Tools container is a one-off container: it is no running world.
        var status = await first.RefreshStatus(default);
        Check(!status.Running && !first.Running, "A session's Tools container up with the database does not count as the world's server running.");
        await first.EndSession();
        await second.EndSession();
        docker.Reset();

        // The command line starts the world while the window's session is still starting, and the window closes while
        // Compose starts the world: the world's start waits for the session's start, leaves the window's Tools container to
        // it, and no database stop runs until Compose is done; the window's end then removes its container.
        docker.ToolsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.UpGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window.OpenSession();
        await Within(docker.ToolsBegan.Task, "the session's Tools start");
        var start = Task.Run(() => command.StartWorld(default));
        await Task.WhenAny(docker.UpBegan.Task, Task.Delay(400));
        docker.ToolsGate.SetResult();
        await Within(docker.UpBegan.Task, "the world's start");
        var close = Task.Run(window.EndSession);
        await Task.WhenAny(close, Task.Delay(400));
        docker.UpGate.SetResult();
        await Within(start, "the world start");
        await Within(close, "the window's close");
        var events = docker.Events;
        int toolsEnd = At(events, "end", OverlapDocker.StartsTools), upBegin = At(events, "begin", OverlapDocker.Up),
            upEnd = At(events, "end", OverlapDocker.Up);
        Check(toolsEnd >= 0 && upBegin > toolsEnd, "A world start waits for a session's start to finish before Compose starts the world.");
        Check(At(events, "begin", OverlapDocker.RemovesTools, toolsEnd) is var removed && removed > upEnd,
            "A world start leaves the Tools container of another launcher's session that uses it, and that session's end removes it once Compose is done.");
        Check(!events.Take(upEnd).Any(e => OverlapDocker.StopsDatabase(e.Line)),
            "No database stop runs while Compose starts the world, also when the window closes its session then.");
        Check(command.Running && docker.ServerUp && docker.DatabaseUp && !window.HasSession,
            "The world started with the window's session ended during its start, and its database runs.");
        Check(docker.Count(OverlapDocker.StopsDatabase) == 0, "Closing the window while the world starts leaves the world's database running.");
        await Clear();

        // The window's own world start hands its session's database over: no database stop runs at all.
        await window.ReadRoster(default);
        await window.StartWorld(default);
        Check(docker.Count(OverlapDocker.StopsDatabase) == 0 && docker.DatabaseUp && docker.ServerUp && window.Running && !window.HasSession,
            "Starting the world releases the session's Tools container and keeps the database the session started, for the world's server.");
        await Clear();

        // The window's session holds the database; the command line starts the world; the window then closes: the world runs.
        await window.ReadRoster(default);
        await command.StartWorld(default);
        Check(await window.EndSession() && docker.Count(OverlapDocker.StopsDatabase) == 0 && docker.DatabaseUp && docker.ServerUp,
            "Closing the window while the world runs leaves the world's database running, also when its session started that database.");
        await Clear();

        // Another launcher process uses the session's containers (it holds launcher-session.lock shared): this window's
        // close leaves them running, and so does a world start, which leaves that launcher's Tools container to it.
        await window.ReadRoster(default);
        // The session's start removes a stale container of its name before it starts its own: removals count from here.
        int removes = docker.Count(OverlapDocker.RemovesTools);
        using (new FileStream(Path.Combine(install, "launcher-session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Check(await window.EndSession() && docker.Count(OverlapDocker.RemovesTools) == removes && docker.Count(OverlapDocker.StopsDatabase) == 0 &&
                docker.ToolsUp && docker.DatabaseUp,
                "A session's end leaves the Tools container and the database running while another launcher process uses them.");
            await command.StartWorld(default);
            Check(docker.Count(OverlapDocker.RemovesTools) == removes && docker.ToolsUp && command.Running,
                "A world start leaves the Tools container another launcher process uses, and the world starts beside it.");
        }
        await Clear();

        // Two launcher processes on one world (two PlayerWorlds, each with its own share of launcher-session.lock): the window
        // closes while a command line's account read runs in the Tools container they share. The read runs to its end in
        // that container, and the command line's end, the last one out, removes the container and stops the database.
        var cli = World();
        await window.ReadRoster(default);
        int cliRemoves = docker.Count(OverlapDocker.RemovesTools);
        docker.ListGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.ListBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = Task.Run(() => cli.ReadRoster(default));
        await Within(docker.ListBegan.Task, "the command line's account read");
        bool windowClosed = await window.EndSession();
        bool keptDuringRead = docker.ToolsUp && docker.DatabaseUp && docker.Count(OverlapDocker.RemovesTools) == cliRemoves && docker.Count(OverlapDocker.StopsDatabase) == 0;
        docker.ListGate.SetResult();
        WorldAccount[]? cliList = null;
        try { cliList = await read; }
        catch (IOException) { }
        Check(windowClosed && keptDuringRead && cliList != null && cliList.Select(a => a.Username).SequenceEqual(["pilot"]) &&
            docker.Count(OverlapDocker.StartsTools) == 1 && docker.Count(line => line.Contains("list-eve-accounts", StringComparison.Ordinal)) == 2,
            "A launcher's session end while another launcher process reads accounts in their shared Tools container leaves that read running to its end, run once.");
        Check(await cli.EndSession() && !docker.ToolsUp && !docker.DatabaseUp && docker.Count(OverlapDocker.RemovesTools) == cliRemoves + 1 && docker.Count(OverlapDocker.StopsDatabase) == 1,
            "Once both launchers are done, the last session's end removes the Tools container and stops the database: nothing is left running.");
        await Clear();

        // Another launcher process holds world.lock (its world start runs): this window's close leaves the database running.
        await window.ReadRoster(default);
        using (new FileStream(Path.Combine(install, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Check(await window.EndSession() && docker.Count(OverlapDocker.StopsDatabase) == 0 && docker.DatabaseUp && !docker.ToolsUp,
                "A session's end removes its Tools container and leaves the database running while another launcher action holds world.lock.");
        await Clear();

        // A world start that fails, on a world that ran before: the window shows what is left, not "World running".
        docker.ServerUp = docker.DatabaseUp = docker.FailUp = true;
        string? failure = null;
        try { await command.StartWorld(default); }
        catch (IOException error) { failure = error.Message; }
        Check(failure != null && !command.Running && !(await command.RefreshStatus(default)).Running,
            "After a failed world start the world's status is not running.");
        Check(failure!.StartsWith("Starting the world failed: The world's database stopped while the world was starting. Details are in ", StringComparison.Ordinal) &&
            !failure.Contains('\n') && !failure.Contains("#12", StringComparison.Ordinal) && !failure.Contains("Container ", StringComparison.Ordinal),
            "A failed world start says why in one plain line and names the log, without Docker's own output: " + failure);
        await Clear();
    }
}
