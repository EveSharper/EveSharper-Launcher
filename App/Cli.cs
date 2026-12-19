using System.IO;
using System.Runtime.Versioning;
using System.Text;

namespace EveSharper.Launcher;

// Every launcher action as a command: EveSharper.Launcher.exe [--folder <install folder>] <command> ...
// Progress goes to standard error, results to standard output. Exit codes: 0 done, 1 failed, 2 usage error.
internal static class Cli
{
    internal const string Usage = """
        EveSharper.Launcher [--folder <install folder>] [--support-zip <player-support.zip>] <command>

          prepare [world options] [--install-docker] [--static-cache <file>] [--sde <zip>]
                                    the whole first-time setup the Install button runs
          docker status | start | install
          source show | fetch | set --main
                                    Sharper's main (the default): the commit this folder runs, checked after download
                                    a Sharper source zip (GitHub's Download ZIP) in a new install folder is built instead
          source update [--apply]           show whether Sharper's main has moved past this folder's commit, or whether a
                                    folder built from a source zip now holds another one or main has a newer commit;
                                    --apply copies a hosted world's database first, then rebuilds the tools (and the
                                    world's image) from it; a zip folder that takes main follows main from then on
          source set --github <owner/repo[@ref]> --unreviewed | set --folder <path> --unreviewed
                                    build your own choice of Sharper instead, not Sharper's main
          image build
          tools build                        build Sharper's tools from source with the pinned .NET SDK
          cache build [--sde <zip>] [--client <folder>] | import <file>
          client install [--source <url|file>] | use <folder> | configure [--remote] | restore | revoke
                                    --source: the EVE client archive from a URL (tried before the pinned sources) or
                                    a file; either is used only when its SHA-256 matches the pinned archive
                                    use: an EVE client folder you already have anywhere (build 3724492), used where
                                    it is once Sharper checks it; removing the client later only forgets it
          world setup [world options] | start | stop | status | logs [--lines <n>]
          world remove [--data] --confirm REMOVE
          world restore --confirm RESTORE   put back the copy of the world an accepted Sharper update took first, with
                                    the Sharper it ran then; the world's newer database is dropped
          account list | create <login> | import <login> <snapshot.json>
                                    create reads the password from EVESHARPER_EVE_PASSWORD
          play [-- <client arguments>]
          connect <host> [--port <n>] [--tls on|off] | connect --link <evesharper://...>
          settings show | set <key> <value>
          remove [--client] [--server] [--data] --confirm REMOVE

        world options: [--mode local|remote-tls|remote-plaintext] [--listen <ip>] [--address <host>] [--port <n>]
                       [--cert-file <pem> --key-file <pem>]   (default: local on 127.0.0.2)
                       a shared world listens on this PC's network address (--listen, default: --address when it is
                       one, else this PC's only one), never on 0.0.0.0 or 127.0.0.1 at the ports this PC's client needs
        The install folder defaults to the launcher's own folder when it holds a Sharper source zip, else to the one the window uses.
        """;

    static readonly string[] Commands =
        ["prepare", "docker", "source", "image", "tools", "cache", "client", "world", "account", "play", "connect", "settings", "remove", "help"];
    static readonly string[] GlobalOptions = ["--folder", "--support-zip"];

    internal sealed class UsageException(string message) : Exception(message);

    sealed class ConsoleProgress : IProgress<string>
    {
        public void Report(string message) => Console.Error.WriteLine(message);
    }

    // The arguments without the global options, and those options.
    internal sealed record Parsed(string[] Words, string? Folder, string? SupportZip);

    internal static Parsed Parse(string[] args)
    {
        var words = new List<string>();
        string? folder = null, supportZip = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--") { words.AddRange(args[i..]); break; }
            if (GlobalOptions.Contains(args[i]) && words.Count == 0)
            {
                if (i + 1 >= args.Length) throw new UsageException(args[i] + " needs a value.");
                if (args[i] == "--folder") folder = args[++i]; else supportZip = args[++i];
                continue;
            }
            words.Add(args[i]);
        }
        return new(words.ToArray(), folder, supportZip);
    }

    internal static bool Handles(string[] args)
    {
        try { return Parse(args).Words is [var first, ..] && Commands.Contains(first); }
        catch (UsageException) { return args.Length > 0 && GlobalOptions.Contains(args[0]); }
    }

    static string ProfileDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper");

    // The launcher's own folder when it sits beside a Sharper source zip, else the folder the window last used, so the
    // command line and the window act on the same world.
    internal static string DefaultFolder(string profileDirectory)
    {
        string file = Path.Combine(profileDirectory, "world-path.txt");
        return Path.GetFullPath(PlayerWorld.ZipFolder() ?? (File.Exists(file) ? File.ReadAllText(file).Trim() : Path.Combine(profileDirectory, "World")));
    }

    internal static int Run(string[] args)
    {
        // A redirected stream carries UTF-8, so text such as "…" reads in a file or a pipe as in a terminal; Windows would
        // write it in a console code page, and a launcher run without a console has none.
        var utf8 = new UTF8Encoding(false);
        if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try { return RunAsync(args, cancel.Token).GetAwaiter().GetResult(); }
        catch (UsageException error) { Console.Error.WriteLine(error.Message); Console.Error.WriteLine(Usage); return 2; }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 1; }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    // Reads "--name value" options and flags out of the words after the command.
    internal sealed class Options
    {
        readonly List<string> rest;
        internal Options(IEnumerable<string> words) => rest = words.ToList();

        internal string? Value(string name)
        {
            int i = rest.IndexOf(name);
            if (i < 0) return null;
            if (i + 1 >= rest.Count) throw new UsageException(name + " needs a value.");
            string value = rest[i + 1];
            rest.RemoveRange(i, 2);
            return value;
        }

        internal bool Flag(string name) => rest.Remove(name);

        internal string Positional(string what)
        {
            if (rest.Count == 0 || rest[0].StartsWith("--", StringComparison.Ordinal)) throw new UsageException("Name " + what + ".");
            string value = rest[0];
            rest.RemoveAt(0);
            return value;
        }

        internal void End()
        {
            if (rest.Count != 0) throw new UsageException("Unexpected argument: " + rest[0]);
        }

        internal void Confirm(string word = "REMOVE", string why = "Removal deletes files")
        {
            if (Value("--confirm") != word) throw new UsageException($"{why}; add --confirm {word}.");
        }

        internal WorldMode Mode()
        {
            string mode = Value("--mode") ?? "local";
            string? listen = Value("--listen"), address = Value("--address"), port = Value("--port");
            string? cert = Value("--cert-file"), key = Value("--key-file");
            if (port != null && !int.TryParse(port, out _)) throw new UsageException("--port needs a number.");
            if (mode != "local" && listen == null)
            {
                var network = WorldSharing.LanAddresses();
                listen = WorldMode.DefaultListen(address, network) ?? throw new UsageException(
                    "Name the network address of this PC that players reach with --listen (" +
                    (network.Length == 0 ? "this PC has none" : string.Join(", ", network.Select(a => a.ToString()))) + ").");
            }
            var result = mode == "local" ? WorldMode.Local(listen) with { CertificateFile = cert, KeyFile = key }
                : new WorldMode(mode, listen!, address, port == null ? 26000 : int.Parse(port),
                    cert == null ? null : Path.GetFullPath(cert), key == null ? null : Path.GetFullPath(key));
            try { result.Validate(); }
            catch (InvalidDataException error) { throw new UsageException(error.Message); }
            return result;
        }
    }

    static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        var parsed = Parse(args);
        if (parsed.Words is not [var command, .. var tail] || !Commands.Contains(command)) throw new UsageException("Name a command.");
        if (command == "help") { Console.WriteLine(Usage); return 0; }
        var progress = new ConsoleProgress();
        string folder = Path.GetFullPath(parsed.Folder ?? DefaultFolder(ProfileDirectory));
        var world = new PlayerWorld(folder, progress, parsed.SupportZip == null ? null : Path.GetFullPath(parsed.SupportZip));
        // The world's database stays up for the command's account actions and is stopped again when it ends.
        await using var session = world.SessionScope();
        // An install the earlier launcher made is converted on the first start of this launcher.
        world.AdoptOldInstall();
        string? sub = tail.FirstOrDefault(w => !w.StartsWith("--", StringComparison.Ordinal));
        var options = new Options(command is "prepare" or "play" or "connect" or "remove" ? tail : tail.Skip(1));
        string Sub(params string[] allowed) =>
            sub != null && allowed.Contains(sub) && tail[0] == sub ? sub : throw new UsageException($"Use {command} {string.Join(" | ", allowed)}.");

        switch (command)
        {
            case "prepare":
            {
                var mode = options.Mode();
                bool install = options.Flag("--install-docker");
                string? cache = Full(options.Value("--static-cache")), sde = Full(options.Value("--sde"));
                options.End();
                // Where the install's time went, step by step, also when it failed (the same table is in logs/tools.log).
                try { await world.Prepare(new PrepareOptions(mode, install, cache, sde), token); }
                finally
                {
                    if (world.LastInstall is { } times)
                        foreach (string row in InstallRun.Table(times)) Console.WriteLine(row);
                }
                Console.WriteLine("Ready. Create an account (account create <login>), then play.");
                return 0;
            }
            case "docker":
                switch (Sub("status", "start", "install"))
                {
                    case "status":
                        options.End();
                        var state = await world.DockerStatus(token);
                        Console.WriteLine($"{state}: {DockerEngine.Describe(state)}");
                        return state == DockerState.Ready ? 0 : 1;
                    case "start": options.End(); await world.StartDocker(token); Console.WriteLine("Docker is running."); return 0;
                    default: options.End(); await world.InstallDocker(token); Console.WriteLine("Docker Desktop is installed."); return 0;
                }
            case "source":
                switch (Sub("show", "set", "fetch", "update"))
                {
                    case "show":
                        options.End();
                        var source = world.Shown;
                        Console.WriteLine("Source: " + source.Describe);
                        if (source.IsMain) Console.WriteLine("Installed: " + (world.InstalledSharper is { } installed ? "Sharper's main at " + installed.Describe : "not yet"));
                        Console.WriteLine("Fetched: " + (source.Fetched(world.Root) ?? (source.Current(world.Root) != null ? "another source's tree; the next build fetches this one" : "not yet")));
                        return 0;
                    case "set":
                    {
                        string? github = options.Value("--github"), local = options.Value("--folder");
                        bool main = options.Flag("--main"), unreviewed = options.Flag("--unreviewed");
                        options.End();
                        if ((github != null ? 1 : 0) + (local != null ? 1 : 0) + (main ? 1 : 0) != 1 || unreviewed == main)
                            throw new UsageException("Use source set --main, or source set --github <owner/repo[@ref]> --unreviewed or --folder <path> --unreviewed " +
                                "to build a Sharper that is not Sharper's main.");
                        SharperSource chosen;
                        if (main) chosen = SharperSource.Main;
                        else if (local != null) chosen = SharperSource.Local(local);
                        else
                        {
                            int at = github!.IndexOf('@');
                            chosen = at < 0 ? SharperSource.GitHub(github, null) : SharperSource.GitHub(github[..at], github[(at + 1)..]);
                        }
                        world.SetSource(chosen);
                        Console.WriteLine("Source saved: " + chosen.Describe);
                        return 0;
                    }
                    case "update":
                    {
                        bool apply = options.Flag("--apply");
                        options.End();
                        var current = world.Source;
                        if (!current.IsMain && current.Zip == null)
                            throw new InvalidOperationException("This folder builds " + current.Describe + "; source set --main follows Sharper's main.");
                        string running = current.Zip != null ? current.Describe
                            : "main at " + (world.InstalledSharper ?? throw new InvalidOperationException("Sharper is not installed in this folder yet; installing takes main's newest commit.")).Describe;
                        if (await world.CheckSharperUpdate(token) is not { } update)
                        {
                            Console.WriteLine("Sharper is up to date: " + running + ".");
                            return 0;
                        }
                        if (!apply)
                        {
                            Console.WriteLine($"Sharper update: this folder runs {update.Installed}; on offer is {update.Offered}.");
                            Console.WriteLine("Apply it with: source update --apply");
                            return 0;
                        }
                        await world.UpdateSharper(update, token);
                        Console.WriteLine("Sharper updated to " + update.Offered + ".");
                        return 0;
                    }
                    default: options.End(); Console.WriteLine(await world.FetchSource(token)); return 0;
                }
            case "image": Sub("build"); options.End(); await world.BuildImage(token); Console.WriteLine("Image built."); return 0;
            case "tools": Sub("build"); options.End(); await world.BuildTools(token); Console.WriteLine("Tools built."); return 0;
            case "cache":
                if (Sub("build", "import") == "build")
                {
                    string? sde = Full(options.Value("--sde")), client = Full(options.Value("--client"));
                    options.End();
                    await world.BuildStaticCache(sde, client, token);
                    Console.WriteLine("Static cache built.");
                }
                else
                {
                    string file = Path.GetFullPath(options.Positional("the static cache file"));
                    options.End();
                    world.ImportStaticCache(file);
                    Console.WriteLine("Static cache copied into the world.");
                }
                return 0;
            case "client":
                switch (Sub("install", "use", "configure", "restore", "revoke"))
                {
                    case "use":
                        string chosen = Path.GetFullPath(options.Positional("the EVE client folder"));
                        options.End();
                        await world.UseClient(chosen, token);
                        Console.WriteLine("Using the EVE client in " + chosen + ".");
                        break;
                    case "install":
                        string? source = options.Value("--source");
                        options.End();
                        if (source != null && PlayerAssets.DownloadUrl(source) == null)
                        {
                            source = Path.GetFullPath(source);
                            if (!File.Exists(source)) throw new UsageException("--source names neither an http(s) URL nor an existing file: " + source);
                        }
                        await world.InstallClient(token, source); await world.InstallPlayerTools(token); Console.WriteLine("Client installed."); break;
                    case "configure": bool remote = options.Flag("--remote"); options.End(); await world.ConfigureClient(remote, token); Console.WriteLine("Client configured."); break;
                    case "restore": options.End(); await world.RestoreClient(token); Console.WriteLine("Client files restored."); break;
                    default: options.End(); await world.RevokeClient(token); break;
                }
                return 0;
            case "world": return await WorldCommand(world, Sub("setup", "start", "stop", "status", "logs", "remove", "restore"), options, token);
            case "account": return await AccountCommand(world, Sub("list", "create", "import"), options, token);
            case "play":
            {
                string[] extra = TakeClientArguments(tail, out var before);
                new Options(before).End();
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(PlayerWorld.PlatformNotice);
                await Play(world, extra, token);
                return 0;
            }
            case "connect":
            {
                string[] extra = TakeClientArguments(tail, out var before);
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(PlayerWorld.PlatformNotice);
                await Connect(world, new Options(before), extra, token);
                return 0;
            }
            case "settings":
            {
                var preferences = new LauncherPreferences(ProfileDirectory);
                if (preferences.ReadError != null) throw new IOException("The launcher settings could not be read: " + preferences.ReadError);
                if (Sub("show", "set") == "show")
                {
                    options.End();
                    foreach (var (key, value) in preferences.All().OrderBy(p => p.Key, StringComparer.Ordinal)) Console.WriteLine($"{key} = {value}");
                    return 0;
                }
                string name = options.Positional("the setting"), text = options.Positional("its value");
                options.End();
                preferences.Set(name, text);
                await preferences.FlushAsync();
                Console.WriteLine("Saved.");
                return 0;
            }
            default:
            {
                var parts = (options.Flag("--client") ? SetupRemoval.Parts.Client : 0) | (options.Flag("--server") ? SetupRemoval.Parts.Server : 0) |
                    (options.Flag("--data") ? SetupRemoval.Parts.Database : 0);
                options.Confirm();
                options.End();
                if (parts == SetupRemoval.Parts.None) throw new UsageException("Name what to remove: --client, --server and/or --data.");
                Console.WriteLine(await world.Remove(parts, token));
                return 0;
            }
        }
    }

    static string? Full(string? path) => path == null ? null : Path.GetFullPath(path);

    static string[] TakeClientArguments(string[] tail, out string[] before)
    {
        int split = Array.IndexOf(tail, "--");
        before = split < 0 ? tail : tail[..split];
        return split < 0 ? [] : tail[(split + 1)..];
    }

    static async Task<int> WorldCommand(PlayerWorld world, string sub, Options options, CancellationToken token)
    {
        switch (sub)
        {
            case "setup":
            {
                var mode = options.Mode();
                options.End();
                await world.SetupWorld(mode, token);
                Console.WriteLine(world.ConnectionLink is { } link ? "World set up. Players connect with " + link : "World set up.");
                return 0;
            }
            case "start": options.End(); await world.StartWorld(token); return 0;
            case "stop": options.End(); await world.Stop(); Console.WriteLine("World stopped."); return 0;
            case "status":
            {
                options.End();
                var status = await world.RefreshStatus(token);
                Console.WriteLine($"{(status.Running ? "running" : "stopped")}{(status.Running && !status.Healthy ? " (not healthy yet)" : "")}: {status.Summary}");
                if (world.Env is { } env) Console.WriteLine(env.Mode == "remote" ? "Players connect with " + env.Connection : "Published on " + env.Bind);
                var shown = world.Shown;
                Console.WriteLine("Sharper: " + (shown.IsMain ? world.InstalledSharper is { } installed ? "main at " + installed.Describe : "not installed" : shown.Describe));
                if (world.LastCopy is { } copy)
                    Console.WriteLine("World copy: taken " + copy.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
                        " before a Sharper update, with " + copy.Description + "; world restore --confirm RESTORE puts it back.");
                return 0;
            }
            case "restore":
            {
                options.Confirm("RESTORE", "Restoring replaces the world's database with its copy");
                options.End();
                var copy = await world.RestoreCopy(token);
                Console.WriteLine("World restored from its copy of " + copy.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
                    ", running " + copy.Description + ".");
                return 0;
            }
            case "logs":
            {
                string? lines = options.Value("--lines");
                options.End();
                if (lines != null && !int.TryParse(lines, out _)) throw new UsageException("--lines needs a number.");
                Console.Write(await world.Logs(lines == null ? 200 : int.Parse(lines), token));
                return 0;
            }
            default:
            {
                bool data = options.Flag("--data");
                options.Confirm();
                options.End();
                Console.WriteLine(await world.Remove(SetupRemoval.Parts.Server | (data ? SetupRemoval.Parts.Database : 0), token));
                return 0;
            }
        }
    }

    static async Task<int> AccountCommand(PlayerWorld world, string sub, Options options, CancellationToken token)
    {
        switch (sub)
        {
            case "list":
                options.End();
                foreach (var account in await world.ReadRoster(token)) Console.WriteLine(account.DisplayName);
                return 0;
            case "create":
            {
                string login = options.Positional("the login");
                options.End();
                string password = Environment.GetEnvironmentVariable("EVESHARPER_EVE_PASSWORD") is { Length: > 0 } secret ? secret
                    : throw new UsageException("Set EVESHARPER_EVE_PASSWORD to the new account's password.");
                await world.CreateAccount(login, password, token);
                Console.WriteLine("Account created: " + login);
                return 0;
            }
            default:
            {
                string login = options.Positional("the login"), snapshot = Path.GetFullPath(options.Positional("the snapshot file"));
                options.End();
                await world.Import(login, snapshot, token);
                Console.WriteLine("Character imported.");
                return 0;
            }
        }
    }

    // Sharper's start-client runs as a child of this process and ends the client with it, so the command waits until the game
    // closes. The first start-client from a folder starts every later client too, so its command stays until the last one closes;
    // Ctrl+C sends Ctrl+Break to this command's start-client, and from the first command that closes every client.
    [SupportedOSPlatform("windows")]
    static async Task Play(PlayerWorld world, string[] extra, CancellationToken token)
    {
        await world.Play(token, extra);
        try
        {
            Console.Error.WriteLine("EVE is running. The world keeps running after the game closes (world stop stops it).");
            if (world.ClientCompletion is { } completion) await completion.WaitAsync(token);
        }
        finally { await world.CloseClient(); }
    }

    [SupportedOSPlatform("windows")]
    static async Task Connect(PlayerWorld world, Options options, string[] extra, CancellationToken token)
    {
        string? linkText = options.Value("--link"), port = options.Value("--port"), tls = options.Value("--tls");
        WorldConnectionLink link;
        if (linkText != null)
        {
            options.End();
            if (port != null || tls != null) throw new UsageException("A connection link already names the port and TLS.");
            link = WorldConnectionLink.Parse(linkText) ?? throw new UsageException("That is not a valid evesharper:// connection link.");
        }
        else
        {
            string host = options.Positional("the server address");
            options.End();
            if (port != null && !int.TryParse(port, out _)) throw new UsageException("--port needs a number.");
            if (tls is not (null or "on" or "off")) throw new UsageException("Use --tls on or --tls off.");
            link = new(host, port == null ? 26000 : int.Parse(port), tls != "off", null);
        }
        // Join builds the tools when missing; installing here only does the slow parts up front for a new folder.
        if (!world.ClientInstalled) { await world.InstallClient(token); await world.InstallPlayerTools(token); }
        await world.Join(link, token, extra);
        try
        {
            Console.Error.WriteLine($"EVE is running on {link.Address}:{link.Port}. Close the game to end this command; Ctrl+C closes it.");
            if (world.ClientCompletion is { } completion) await completion.WaitAsync(token);
        }
        finally { await world.CloseClient(); }
    }
}
