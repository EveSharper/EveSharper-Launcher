using System.IO;
using System.IO.Compression;

namespace EveSharper.Launcher;

// Where Sharper's start-client takes the client: the Compose ports of a world on this PC, published on a 127.x address
// other than 127.0.0.1 (the client's relay holds that one), or a world's player listener, which carries chat, the game,
// images and the gateway in plaintext, over TLS, or over TLS to a pinned key.
internal sealed record ClientRoute(string? World, string? Server, int ServerPort, bool Tls, string? Pin)
{
    internal static readonly int[] WorldPorts = [5222, 26000, 26001, 26002, 26003];
    static readonly int[] ListenerPorts = [5222, 26000, 26001, 26003];

    internal static ClientRoute Local(string world) => new(world, null, 0, false, null);

    internal static ClientRoute Listener(WorldConnectionLink link)
    {
        string host = link.Address.Trim('[', ']');
        if (host.Length == 0 || host.StartsWith('-') || Uri.CheckHostName(host) == UriHostNameType.Unknown || link.Port is < 1 or > 65535)
            throw new IOException("Enter the server's IP address or hostname and port.");
        return new(null, host, link.Port, link.Tls || link.Pin != null, link.Pin);
    }

    internal bool Remote => Server != null;
    int[] Ports => Remote ? ListenerPorts : WorldPorts;
    static string UriHost(string host) => Uri.CheckHostName(host) == UriHostNameType.IPv6 ? $"[{host}]" : host;

    internal IEnumerable<string> Options()
    {
        if (!Remote) return ["--world", World!];
        var options = new List<string> { "--remote", $"{UriHost(Server!)}:{ServerPort}" };
        if (Tls) options.Add("--tls");
        if (Pin != null) options.AddRange(["--pin", Pin]);
        return options;
    }

    // Where the dry run must say each port goes.
    internal IReadOnlyDictionary<int, string> Forwards() => Ports.ToDictionary(port => port, port =>
    {
        if (!Remote) return $"{UriHost(World!)}:{port}";
        string service = port switch { 26000 => "game", 5222 => "chat", 26003 => "gateway", _ => "images" };
        string transport = !Tls ? "in plaintext" : Pin == null ? "over TLS" : "over TLS to the pinned key";
        return $"{service} through the player listener {UriHost(Server!)}:{ServerPort} {transport}";
    });
}

// What Sharper's `start-client --dry-run` says it will do. The launcher reads it before every start, so a Sharper
// whose start-client does not run the client in its own AppContainer (an older source) is refused instead of started.
internal sealed record ClientPlan(string Program, string Folder, string Container, IReadOnlyDictionary<int, string> Forwards,
    string? Profile = null, IReadOnlyList<string>? Writes = null)
{
    const string Outdated = "This Sharper's start-client does not run the client in its own AppContainer. Update Sharper to main's newest commit (Update Sharper in Settings, or source update --apply).";

    internal static ClientPlan Parse(string output)
    {
        string? program = null, folder = null, container = null, capabilities = null, profile = null;
        bool job = false;
        var forwards = new Dictionary<int, string>();
        var writes = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("Program: ", StringComparison.Ordinal)) program = line[9..];
            else if (line.StartsWith("Folder: ", StringComparison.Ordinal)) folder = line[8..];
            else if (line.StartsWith("Container: ", StringComparison.Ordinal)) container = line[11..];
            else if (line.StartsWith("Capabilities: ", StringComparison.Ordinal)) capabilities = line[14..];
            else if (line.StartsWith("Job: ", StringComparison.Ordinal)) job = true;
            else if (line.StartsWith("Argument: " + ProfileArgument, StringComparison.OrdinalIgnoreCase))
                profile = profile == null ? line[("Argument: " + ProfileArgument).Length..]
                    : throw new InvalidDataException("Sharper's start-client named the client's settings profile twice.");
            else if (line.StartsWith("Write: ", StringComparison.Ordinal))
                writes.Add(line.EndsWith(LowIntegrity, StringComparison.Ordinal) ? line[7..^LowIntegrity.Length] : line[7..]);
            // The client before isolation got the launcher's own environment, minus the variables these lines named.
            else if (line.StartsWith("Unset: ", StringComparison.Ordinal)) throw new InvalidDataException(Outdated);
            else if (line.StartsWith("Forward: 127.0.0.1:", StringComparison.Ordinal) && line.IndexOf(" -> ", StringComparison.Ordinal) is var arrow and > 19 &&
                int.TryParse(line[19..arrow], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port))
                forwards[port] = line[(arrow + 4)..];
        }
        if (container == null || capabilities != "none" || !job || forwards.Count == 0) throw new InvalidDataException(Outdated);
        if (program == null || folder == null) throw new InvalidDataException("Sharper's start-client did not describe how to start the client.");
        return new(program, folder, container, forwards, profile, writes);
    }

    const string ProfileArgument = "/settingsprofile=", LowIntegrity = " (low integrity)";

    // The plan starts this world's own client with the slot's settings profile, lets it write only its cache and that
    // profile's folder, and forwards exactly the route's ports to the route's world.
    internal void CheckFor(string client, ClientRoute route, int slot = 1)
    {
        string bin = Path.GetFullPath(Path.Combine(client, "tq", "bin64"));
        if (!Path.GetFullPath(Program).Equals(Path.Combine(bin, "exefile.exe"), StringComparison.OrdinalIgnoreCase) ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder)).Equals(bin, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Sharper's start-client named a program outside this world's EVE client.");
        var wanted = route.Forwards();
        if (wanted.Count != Forwards.Count || wanted.Any(pair => !Forwards.TryGetValue(pair.Key, out var target) || target != pair.Value))
            throw new InvalidDataException("Sharper's start-client would forward the client somewhere other than this world.");
        string profile = NativeTools.ProfileFor(slot);
        if (Profile != profile)
            throw new InvalidDataException($"Sharper's start-client would start the client with the settings profile {Profile ?? "(none)"}, not {profile}.");
        string[] writable = [Path.Combine(client, "tq", "cache"), Path.Combine(client, "tq", "settings_" + profile)];
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var named = (Writes ?? []).Select(Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (named.Count != (Writes ?? []).Count || !named.SetEquals(writable.Select(Full)))
            throw new InvalidDataException($"Sharper's start-client would let the client write other folders than its cache and its settings profile {profile}.");
    }
}

// Sharper's Tools, built on this PC from the fetched source with a pinned .NET SDK and run with the launcher's bundled
// .NET runtime: build-static-cache loads the client's python27.dll in-process, and start-client runs the client in a
// Windows AppContainer, so neither runs in a Linux container. A player who only connects needs no Docker.
internal sealed class NativeTools(ICommandRunner commands, string dotnet, string folder)
{
    internal const string Folder = "sharper-tools";
    internal const string SdkFolder = "dotnet-sdk-10.0.405";
    // The SDK that builds the tools (SHA-512 0f6f74b0…9237c282 in Microsoft's release metadata for 10.0.16).
    internal static readonly PlayerAssets.Archive Sdk = new("dotnet-sdk-10.0.405-win-x64.zip", 303609984,
        "D88229E853E254122027AF63A802D62BBC70E3E83779B1A7ADFEBB00DEF9C794",
        "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip") { UnpackedBytes = 812_161_521 };
    // Whether the unpacked SDK holds exactly the archive's files with the archive's bytes, and no link to elsewhere.
    internal static bool Unpacked(string zipPath, string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in new DirectoryInfo(full).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (item is FileInfo) present.Add(Path.GetRelativePath(full, item.FullName));
        }
        using var zip = ZipFile.OpenRead(zipPath);
        int files = 0;
        var mine = new byte[1 << 16];
        var theirs = new byte[1 << 16];
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            files++;
            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (!present.Contains(relative)) return false;
            using var expected = entry.Open();
            using var actual = File.OpenRead(Path.Combine(full, relative));
            if (actual.Length != entry.Length) return false;
            while (true)
            {
                int read = expected.ReadAtLeast(theirs, theirs.Length, throwOnEndOfStream: false);
                if (actual.ReadAtLeast(mine, read, throwOnEndOfStream: false) != read || !mine.AsSpan(0, read).SequenceEqual(theirs.AsSpan(0, read))) return false;
                if (read < theirs.Length) break;
            }
        }
        return files == present.Count;
    }

    internal static readonly string ToolsProject = Path.Combine("src", "EveSharper.Tools", "EveSharper.Tools.csproj");
    internal string Dll => Path.Combine(folder, "EveSharper.Tools.dll");
    internal bool Present => File.Exists(Dll);

    internal Command Command(params string[] arguments) => new(dotnet, [Dll, .. arguments])
    {
        Environment = new Dictionary<string, string?> { ["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet), ["DOTNET_ROLL_FORWARD"] = null },
        WorkingDirectory = folder
    };

    // The same publish as Sharper's Dockerfile, with only the pinned SDK in use and no build server left running.
    internal static Command Publish(string sdkDotnet, string source, string output) =>
        new(sdkDotnet, ["publish", Path.Combine(source, ToolsProject), "-c", "Release", "-o", output, "-p:NuGetAudit=true", "--disable-build-servers"])
        {
            Environment = new Dictionary<string, string?>
            {
                ["DOTNET_ROOT"] = Path.GetDirectoryName(sdkDotnet), ["DOTNET_MULTILEVEL_LOOKUP"] = "0", ["DOTNET_ROLL_FORWARD"] = null,
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
                ["MSBUILDDISABLENODEREUSE"] = "1"
            },
            WorkingDirectory = source
        };

    // The tools name the source they were built from (SharperSource.Identity), so tools from another source are built again.
    internal static async Task Build(ICommandRunner commands, string sdkDotnet, string source, string identity, string destination, IProgress<string> progress, CancellationToken token)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            await ToolLog.Step(progress, "Building Sharper's tools…", () => commands.Checked(Publish(sdkDotnet, source, temp), "Building Sharper's tools", token));
            if (!File.Exists(Path.Combine(temp, "EveSharper.Tools.dll"))) throw new InvalidDataException("Sharper's build wrote no EveSharper.Tools.dll.");
            File.WriteAllText(Path.Combine(temp, SharperSource.IdentityFile), identity);
            string? old = Directory.Exists(destination) ? destination + ".old-" + Guid.NewGuid().ToString("N") : null;
            if (old != null) Directory.Move(destination, old);
            Directory.Move(temp, destination);
            if (old != null) Directory.Delete(old, true);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    // What build-static-cache prints, the EVE client's own Python among it, goes to the install's log, not the status line.
    internal Task<string> BuildStaticCache(string sde, string client, string cache, IProgress<string> progress, CancellationToken token) =>
        ToolLog.Step(progress, "Building game data…", () => commands.Checked(Command("build-static-cache", sde, client, cache), "Building game data", token));

    // configure-client points the client at 127.0.0.1, where start-client's relay listens; --remote also leaves out the
    // crash-report proxy, which a player listener does not carry.
    internal Task<string> ConfigureClient(string client, bool remote, CancellationToken token) =>
        commands.Checked(Command(["configure-client", client, .. remote ? ["--remote"] : Array.Empty<string>()]), "Configuring the EVE client", token);

    // check-dev-client: null when the client holds its build's own files and is configured, else Sharper's reasons.
    internal async Task<string?> CheckClient(string client, CancellationToken token)
    {
        var result = await commands.Run(Command("check-dev-client", client), token);
        return result.ExitCode == 0 ? null : result.Reason;
    }

    // restore-client puts back every listed file an earlier launcher or Sharper's legacy setup-client changed.
    internal Task<string> RestoreClient(string client, IProgress<string> progress, CancellationToken token) =>
        ToolLog.Step(progress, "Restoring the EVE client's own files…", () => commands.Checked(Command("restore-client", client), "Restoring the EVE client's own files", token));

    // The settings profile of the client in slot N among the clients open from one folder (the client keeps its window
    // layout, overview and keys in tq/settings_<profile>): the first uses start-client's default, EveSharper, and a later
    // one EveSharper-N, the names the released launcher gave them, so each client keeps the settings it had.
    internal const string DefaultProfile = "EveSharper";
    internal static string ProfileFor(int slot) => slot <= 1 ? DefaultProfile : DefaultProfile + "-" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // A start-client that runs a client ends with the launcher, and its relay and client with it.
    internal Command StartClient(string client, ClientRoute route, IReadOnlyList<string> extra, int slot = 1, bool dryRun = false) =>
        Command(["start-client", client, .. route.Options(), .. slot > 1 ? ["--profile", ProfileFor(slot)] : Array.Empty<string>(),
            .. dryRun ? ["--dry-run"] : Array.Empty<string>(), .. extra.Count == 0 ? Array.Empty<string>() : ["--", .. extra]]) with { EndsWithLauncher = !dryRun };

    internal async Task<ClientPlan> Plan(string client, ClientRoute route, IReadOnlyList<string> extra, int slot, CancellationToken token)
    {
        var result = await commands.Run(StartClient(client, route, extra, slot, dryRun: true), token);
        // A Sharper before per-client profiles knows no --profile, so a second client would share the first one's settings.
        if (result.ExitCode != 0 && slot > 1 && result.Output.Contains("start-client <client-dir>", StringComparison.Ordinal) &&
            !result.Output.Contains("--profile", StringComparison.Ordinal))
            throw new InvalidDataException("This Sharper's start-client gives every client the same settings, so another client would change the " +
                "first one's. Update Sharper to main's newest commit (Update Sharper in Settings, or source update --apply).");
        if (result.ExitCode != 0) throw new IOException(result.Failure("Planning the EVE client start"));
        var plan = ClientPlan.Parse(result.Output);
        plan.CheckFor(client, route, slot);
        return plan;
    }

    // start-client keeps the client's AppContainer a read permission on the client folder between starts; this takes it back.
    internal Task<string> Revoke(string client, CancellationToken token) =>
        commands.Checked(Command("start-client", client, "--revoke"), "Taking back the EVE client's folder permission", token);
}
