using System.IO.Compression;
using System.Runtime.Versioning;
using EveSharper.Launcher;

// The status line shows the launcher's own step text: what the programs print (the EVE client's own Python during the
// static cache build among it) never reaches it and goes to the install folder's log, which stays within its bound; a
// failed step names the log and shows the program's last lines. The client archive the launcher downloaded is deleted
// once the client is unpacked, kept when the install fails, and an archive the player put in the folder always stays.
internal static partial class HostingChecks
{
    // The line the owner saw on the status line during the static cache build (2026-12-17).
    const string ClientPythonLine = "WARNING:evetypes.localizationUtils:No localization loaders present. Failed to import localizationcache.";

    // A runner whose programs print lines as they run, as real ones do: WARNING lines on the error output.
    sealed class PrintingRunner(Func<Command, (int Exit, string[] Lines)> reply) : ICommandRunner
    {
        public Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
            Action<string>? error = null)
        {
            var (exit, lines) = reply(command);
            foreach (var text in lines) (text.StartsWith("WARNING", StringComparison.Ordinal) ? error ?? line : line)?.Invoke(text);
            return Task.FromResult(new CommandResult(exit, string.Join('\n', lines)));
        }
        public void Launch(Command command) { }
    }

    static string LogText(string install)
    {
        string folder = Path.Combine(install, ToolLog.Folder);
        return Directory.Exists(folder) ? string.Concat(Directory.GetFiles(folder).Order().Select(File.ReadAllText)) : "";
    }

    [SupportedOSPlatform("windows")]
    static async Task StatusAndDisk(string root)
    {
        await StaticCacheLines(Path.Combine(root, "cache-lines"));
        await ToolsBuildLines(Path.Combine(root, "tools-lines"));
        await LogBound(Path.Combine(root, "log-bound"));
        await DownloadedClientGoes(Path.Combine(root, "download-goes"));
    }

    // The static cache build: the client's Python warning reaches the log, never the status line; a failed build shows
    // its last lines and names the log; the static data export the launcher downloaded goes once the cache is built.
    [SupportedOSPlatform("windows")]
    static async Task StaticCacheLines(string install)
    {
        FakeInstall(install);
        string downloads = Directory.CreateDirectory(Path.Combine(install, "downloads")).FullName;
        string sde = Path.Combine(downloads, PlayerAssets.Sde.Name);
        File.WriteAllText(sde, "sde");
        File.WriteAllText(sde + ".downloaded", PlayerAssets.Sde.Sha256);
        int exit = 0;
        var runner = new PrintingRunner(command =>
        {
            if (command.Arguments.Skip(1).FirstOrDefault() != "build-static-cache") return (0, ["ok"]);
            if (exit == 0) File.WriteAllText(command.Arguments[^1], "cache");
            return (exit, ["Loading the static data export", ClientPythonLine, exit == 0 ? "Wrote the static cache" : "Traceback: the cache could not be written"]);
        });
        var said = new List<string>();
        var world = new PlayerWorld(install, new SyncProgress(said), null, runner, Engine(new FakeRunner(DockerReplies())));
        await world.BuildStaticCache(sde, null, default);
        static bool Raw(string line) => line.Contains("evetypes", StringComparison.Ordinal) || line.StartsWith("Loading the static", StringComparison.Ordinal) ||
            line.StartsWith("Wrote the static", StringComparison.Ordinal) || line.StartsWith("Traceback", StringComparison.Ordinal);
        Check(said.Contains("Building game data…") && !said.Any(Raw),
            "The status line shows the static cache build as the launcher's step text, never the lines the client's Python prints.");
        Check(LogText(install).Contains(ClientPythonLine, StringComparison.Ordinal) && LogText(install).Contains("build-static-cache", StringComparison.Ordinal),
            "The static cache build's command and every line it prints reach the install folder's log.");
        Check(!File.Exists(sde) && !File.Exists(sde + ".downloaded"), "The static data export the launcher downloaded is deleted once the cache is built.");

        // A failed build: its last lines and the log in the message, still nothing raw on the status line; the export stays.
        File.WriteAllText(sde, "sde");
        File.WriteAllText(sde + ".downloaded", PlayerAssets.Sde.Sha256);
        File.Delete(Path.Combine(install, "world", "static.evescache"));
        exit = 1;
        said.Clear();
        string? failure = null;
        try { await world.BuildStaticCache(sde, null, default); }
        catch (IOException error) { failure = error.Message; }
        Check(failure != null && failure.StartsWith("Building game data failed: Traceback: the cache could not be written. Details are in ", StringComparison.Ordinal) &&
            !failure.Contains("Loading the static data export", StringComparison.Ordinal) &&
            failure.Contains(Path.Combine(install, ToolLog.Folder, ToolLog.FileName), StringComparison.Ordinal),
            "A failed step's message is one plain line, the program's last line, and names the install folder's log.");
        Check(!said.Any(Raw), "A failed build puts no raw line on the status line.");
        Check(File.Exists(sde) && File.Exists(sde + ".downloaded"), "The downloaded static data export stays when the cache build fails.");
    }

    // Sharper's tools build: what dotnet publish prints goes to the log, the status line says "Building Sharper's tools…".
    static async Task ToolsBuildLines(string install)
    {
        PlayerWorld.Claim(install);
        string source = Directory.CreateDirectory(Path.Combine(install, "source")).FullName;
        const string restoreLine = "  Determining projects to restore...";
        var printing = new PrintingRunner(command =>
        {
            string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(to);
            File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), "built");
            return (0, [restoreLine, "  EveSharper.Tools -> " + to]);
        });
        var said = new List<string>();
        var log = new ToolLog(install);
        await NativeTools.Build(new LoggedCommands(printing, log), "dotnet.exe", source, "identity", Path.Combine(install, NativeTools.Folder), new SyncProgress(said), default);
        Check(said.SequenceEqual(["Building Sharper's tools…"]), "The tools build shows its step text alone on the status line.");
        Check(File.ReadAllText(log.Path).Contains(restoreLine, StringComparison.Ordinal), "What the tools build prints reaches the log.");
    }

    // The log never grows past two files of its bound, keeps the newest lines, keeps the end of one overlong line, and
    // writes nothing into a folder that is not the launcher's yet.
    static async Task LogBound(string install)
    {
        Directory.CreateDirectory(install);
        var before = await new LoggedCommands(new PrintingRunner(_ => (0, ["a line before the folder is the launcher's"])), new ToolLog(install))
            .Run(new Command("docker", ["info"]), default);
        Check(!Directory.Exists(Path.Combine(install, ToolLog.Folder)) && before.Log == null, "No log is written into a folder that is not the launcher's.");
        PlayerWorld.Claim(install);
        var log = new ToolLog(install) { MaxBytes = 4096 };
        for (int line = 0; line < 2000; line++) log.Write($"line {line:D4} " + new string('x', 90));
        var files = Directory.GetFiles(Path.Combine(install, ToolLog.Folder));
        Check(files.Length == 2 && files.All(file => new FileInfo(file).Length <= 4096),
            "The log is bounded: two files at most, each within the bound.");
        Check(File.ReadAllText(log.Path).Contains("line 1999 ", StringComparison.Ordinal), "The log keeps the newest lines.");
        log.Write(new string('y', 10000) + " the reason at the end");
        Check(new FileInfo(log.Path).Length <= 4096 && File.ReadAllText(log.Path).EndsWith(" the reason at the end\n", StringComparison.Ordinal),
            "A line longer than the bound keeps its end within the bound.");
    }

    static byte[] ClientZipWithout(string missing)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var file in ClientFiles.Where(file => file != missing))
            {
                using var writer = new StreamWriter(zip.CreateEntry("EVE Online - 3724492/" + file, CompressionLevel.NoCompression).Open());
                writer.Write(file == "tq/start.ini" ? "[main]\nbuild = 3724492\n" : "contents of " + file);
            }
        return stream.ToArray();
    }

    // The client archive the launcher downloads is deleted once the client is unpacked, stays when the install fails,
    // and a client archive the player put in downloads under the pinned name stays after the install.
    [SupportedOSPlatform("windows")]
    static async Task DownloadedClientGoes(string root)
    {
        var docker = Engine(new FakeRunner(DockerReplies()));
        byte[] zip = ClientZip();
        using (var server = new ArchiveDownloadChecks.RangeServer(zip))
        {
            string install = Path.Combine(root, "downloaded");
            InstallWithoutClient(install);
            var world = new PlayerWorld(install, new Progress<string>(), null, new FakeRunner(_ => Ok), docker) { ClientArchive = Pinned(zip) with { Sources = [server.Url] } };
            await world.InstallClient(default);
            string archive = Path.Combine(install, "downloads", PlayerAssets.Client.Name);
            Check(world.ClientInstalled && File.ReadAllText(Path.Combine(install, "client", "tq", "bin64", "blue.dll")) == "contents of tq/bin64/blue.dll",
                "The downloaded client archive is unpacked into the client folder.");
            Check(!File.Exists(archive) && !File.Exists(archive + ".downloaded") && Directory.GetFiles(Path.Combine(install, "downloads")).Length == 0,
                "The client archive the launcher downloaded is gone once the client is unpacked and checked.");
        }

        byte[] incomplete = ClientZipWithout("ResFiles/0a/0abc");
        using (var server = new ArchiveDownloadChecks.RangeServer(incomplete))
        {
            string install = Path.Combine(root, "failed");
            InstallWithoutClient(install);
            var world = new PlayerWorld(install, new Progress<string>(), null, new FakeRunner(_ => Ok), docker) { ClientArchive = Pinned(incomplete) with { Sources = [server.Url] } };
            await Throws<InvalidDataException>(() => world.InstallClient(default), "An archive whose client lacks files fails the install.", "missing files");
            string archive = Path.Combine(install, "downloads", PlayerAssets.Client.Name);
            Check(File.Exists(archive) && File.ReadAllBytes(archive).SequenceEqual(incomplete),
                "The downloaded client archive stays when the install fails.");
        }

        string own = Path.Combine(root, "players-own");
        InstallWithoutClient(own);
        string put = Path.Combine(Directory.CreateDirectory(Path.Combine(own, "downloads")).FullName, PlayerAssets.Client.Name);
        File.WriteAllBytes(put, zip);
        var mine = new PlayerWorld(own, new Progress<string>(), null, new FakeRunner(_ => Ok), docker) { ClientArchive = Pinned(zip) };
        await mine.InstallClient(default);
        Check(mine.ClientInstalled && File.Exists(put) && File.ReadAllBytes(put).SequenceEqual(zip),
            "A client archive the player put in downloads is used and never deleted by the launcher.");
    }
}
