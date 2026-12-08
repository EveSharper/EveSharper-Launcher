using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveSharper.LocalPlay;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EveSharper.Launcher;

internal sealed class PlayerWorld
{
    [SupportedOSPlatformGuard("windows")]
    internal static bool SupportsLocalPlay => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    internal const string PlatformNotice = "Local Play requires the Windows x64 client and verified Windows isolation on this build.";
    readonly string root;
    readonly ServerInstallation servers;
    readonly IProgress<string> progress;
    readonly string? supportZip;
    string Support => Path.Combine(root, "support-v1");
    string Client => Path.Combine(root, "client");
    string Store => Path.Combine(root, "player.store");
    string PgData => Path.Combine(root, "pgdata");
    string Certificates => Path.Combine(root, "_local", "certs");
    string PgCtl => Path.Combine(Support, "postgres", "bin", "pg_ctl.exe");
    string Dotnet => Path.Combine(Support, "dotnet", "dotnet.exe");
    static bool UsesLocalPlaintext(string runtime) => LocalClientSettings.FromPackage(runtime) != null;
    public LocalClientSettings? LocalSettings => servers.Read() is { } build
        ? LocalClientSettings.FromPackage(servers.Runtime(build.Folder)) : null;
    string Cache(Version version)
    {
        var active = servers.Read() ?? throw new InvalidDataException("Missing installed server.");
        using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(servers.Runtime(active.Folder),"appsettings.json")));
        string revision = version.ToString();
        if (settings.RootElement.TryGetProperty("Launcher", out var launcher) && launcher.TryGetProperty("StaticCacheRevision", out var property))
        {
            string value = property.GetString() ?? "";
            if (!Version.TryParse(value, out var parsed) || parsed.ToString() != value) throw new InvalidDataException("Invalid signed static cache revision.");
            revision = value;
        }
        return Path.Combine(root, "cache", revision, "static.evescache");
    }
    record Keys(string Db, string Game, int Port);
    Process? host;
    LocalPlaySession? localSession;
    IPAddress? hostAddress;
    string? pipe;
    FileStream? playLock;

    public PlayerWorld(string folder, ServerInstallation servers, IProgress<string> progress, string? supportZip = null)
    {
        root = Path.GetFullPath(folder);
        this.servers = servers;
        this.progress = progress;
        this.supportZip = supportZip;
    }

    public bool Running => host is { HasExited: false };
    public bool Ready => servers.Read() is { } build && File.Exists(Cache(build.Version)) &&
        File.Exists(Path.Combine(root, "ready-" + build.Version)) && File.Exists(Store);
    public string LoginPassword => ReadKeys().Game;

    (Version Version, string Runtime) Active()
    {
        var active = servers.Read() ?? throw new InvalidOperationException("Install a server package first.");
        string runtime = servers.Runtime(active.Folder);
        if (!File.Exists(Path.Combine(runtime, "EveSharper.Tools.dll")))
            throw new InvalidDataException("This server release does not include player setup.");
        return (active.Version, runtime);
    }

    public static void Claim(string root)
    {
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".evesharper-world");
        if (File.Exists(marker) && File.ReadAllText(marker) == "EveSharper world 1") return;
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Choose a new, empty folder for the EveSharper world.");
        using var output = new StreamWriter(new FileStream(marker, FileMode.CreateNew));
        output.Write("EveSharper world 1");
    }

    FileStream Lock() => new(Path.Combine(root, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public async Task Prepare(string? archives, bool trustWindows, CancellationToken token, string? portraits = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();
        string sourceFile = Path.Combine(root, "archive-folder.txt");
        if (archives != null && Directory.Exists(archives))
            File.WriteAllText(sourceFile,Path.GetFullPath(archives));
        else if (archives == null && File.Exists(sourceFile) && Directory.Exists(File.ReadAllText(sourceFile)))
            archives = File.ReadAllText(sourceFile);
        var build = Active();
        await EnsureSupport(token);
        if (portraits != null && !Directory.Exists(Path.Combine(root,"portraits")))
        {
            progress.Report("Installing optional agent portraits…");
            await Task.Run(() => PlayerAssets.ExtractPortraits(portraits, Path.Combine(root,"portraits"), token), token);
        }
        string downloads = Path.Combine(root, "downloads");
        if (!Directory.Exists(Client))
        {
            string zip = await PlayerAssets.Obtain(PlayerAssets.Client, downloads, archives, progress, token);
            await Task.Run(() => PlayerAssets.ExtractClient(zip, Client, progress, token), token);
        }
        progress.Report("Preparing the dedicated EVE client…");
        if (LocalClientSettings.FromPackage(build.Runtime) is { } local)
            await PrepareLocalClient(local, archives, token);
        else
        {
            string[] setup = ["setup-client", Client];
            await Tool(build.Runtime, trustWindows ? [.. setup, "--trust"] : setup, token);
            await Tool(build.Runtime, [.. setup, "--check"], token);
        }
        var cache = Cache(build.Version);
        if (!File.Exists(cache))
        {
            var sde = await PlayerAssets.Obtain(PlayerAssets.Sde, downloads, archives, progress, token);
            string cacheDir = Path.GetDirectoryName(cache)!;
            Directory.CreateDirectory(cacheDir);
            string tables = Path.Combine(cacheDir, "tables");
            progress.Report("Reading static data from the EVE client and SDE…");
            await Tool(build.Runtime, ["extract-static", sde, Client, tables], token);
            string staged = cache + "." + Guid.NewGuid().ToString("N");
            try
            {
                progress.Report("Building the server’s static data cache…");
                await Tool(build.Runtime, ["build-cache", tables, Path.Combine(tables, "manifest.json"), staged], token);
                File.Move(staged, cache);
            }
            finally { File.Delete(staged); }
        }
        bool startedDb = await StartDatabase(token);
        try
        {
            progress.Report("Preparing your persistent world and pilot login…");
            await Tool(build.Runtime, ["prepare-world", Store], token, gamePassword: true);
            await Run(HostInfo(build, checkOnly: true), token);
        }
        finally { if (startedDb) await StopDatabase(); }
        File.WriteAllText(Path.Combine(root, "ready-" + build.Version), "3724492");
    }

    Task PrepareLocalClient(LocalClientSettings settings, string? archives, CancellationToken token)
    {
        string source = Path.Combine(root, "archive-folder.txt");
        if (archives == null && File.Exists(source)) archives = File.ReadAllText(source);
        string directory = archives != null && File.Exists(Path.Combine(archives, PlayerAssets.Client.Name))
            ? archives : Path.Combine(root, "downloads");
        return Task.Run(() => settings.Prepare(Client, directory, Path.Combine(Certificates, "evesharper-ca-cert.pem")), token);
    }

    public async Task ApplyClientSettings(string? archives, CancellationToken token)
    {
        string marker = Path.Combine(root, ".evesharper-world");
        if (!File.Exists(marker) || File.ReadAllText(marker) != "EveSharper world 1" || !Directory.Exists(Client))
            throw new InvalidOperationException("Choose an existing EveSharper world with an installed client.");
        using var operation = Lock();
        var local = LocalSettings ?? throw new InvalidOperationException("This server package does not select the local client profile.");
        await PrepareLocalClient(local, archives, token);
    }

    async Task EnsureSupport(CancellationToken token)
    {
        if (File.Exists(Dotnet) && File.Exists(PgCtl)) return;
        progress.Report("Installing the local database and .NET runtime…");
        string temp = Support + "." + Guid.NewGuid().ToString("N");
        try
        {
            await Task.Run(() =>
            {
                using var input = supportZip == null ? Assembly.GetExecutingAssembly().GetManifestResourceStream("player-support.zip")
                    ?? throw new FileNotFoundException("This launcher build is missing its player support archive.") : File.OpenRead(supportZip);
                ZipFile.ExtractToDirectory(input, temp);
                token.ThrowIfCancellationRequested();
                Directory.Move(temp, Support);
            }, token);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    Keys ReadKeys()
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        string path = Path.Combine(root, "login.dat");
        if (!File.Exists(path))
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var keys = new Keys(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
                "Es!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(), ((IPEndPoint)listener.LocalEndpoint).Port);
            var secured = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(keys), null, DataProtectionScope.CurrentUser);
            string pending = path + "." + Guid.NewGuid().ToString("N");
            try { File.WriteAllBytes(pending, secured); File.Move(pending, path); }
            finally { File.Delete(pending); }
        }
        return JsonSerializer.Deserialize<Keys>(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser))!;
    }

    ProcessStartInfo Command(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("EVESHARPER", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        return info;
    }

    ProcessStartInfo ServerCommand(string dll, params string[] args)
    {
        var info = Command(Dotnet, [dll, .. args]);
        var keys = ReadKeys();
        info.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(Dotnet)!;
        info.Environment["EVESHARPER_STORE_SERVER"] = $"Host=127.0.0.1;Port={keys.Port};Username=evesharper;Password={keys.Db};SSL Mode=Disable";
        return info;
    }

    Task<string> Tool(string runtime, string[] args, CancellationToken token, bool gamePassword = false)
    {
        var info = ServerCommand(Path.Combine(runtime, "EveSharper.Tools.dll"), args);
        if (gamePassword) info.Environment["EVESHARPER_EVE_PASSWORD"] = ReadKeys().Game;
        return Run(info, token);
    }

    static async Task<string> Run(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var process = Process.Start(info) ?? throw new IOException("Could not start " + Path.GetFileName(info.FileName));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        var text = (await output + "\n" + await errors).Trim();
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(info.FileName)} exited with code {process.ExitCode}. {text[..Math.Min(text.Length, 900)]}");
        return text;
    }

    bool ownsRunningDatabase;
    Task<string> StopDatabase() => Run(Command(PgCtl, "stop", "-m", "fast", "-w", "-D", PgData), CancellationToken.None);

    async Task<bool> StartDatabase(CancellationToken token)
    {
        var keys = ReadKeys();
        if (!File.Exists(Path.Combine(PgData, "PG_VERSION")))
        {
            progress.Report("Initializing a private PostgreSQL database…");
            string temp = PgData + "." + Guid.NewGuid().ToString("N");
            string passFile = Path.Combine(Path.GetTempPath(), $"evesharper-init-{Guid.NewGuid():N}.txt");
            try
            {
                using (var pw = new StreamWriter(new FileStream(passFile, FileMode.CreateNew))) pw.WriteLine(keys.Db);
                await Run(Command(Path.Combine(Path.GetDirectoryName(PgCtl)!, "initdb.exe"), "-D", temp,
                    "-U", "evesharper", "--auth=scram-sha-256", "--encoding=UTF8", "--locale=C", "--pwfile=" + passFile), token);
                Directory.Move(temp, PgData);
            }
            finally { File.Delete(passFile); if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
        var status = Command(PgCtl, "status", "-D", PgData);
        status.RedirectStandardOutput = status.RedirectStandardError = true;
        using var check = Process.Start(status)!;
        await check.WaitForExitAsync(token);
        if (check.ExitCode == 0) return false;
        if (check.ExitCode != 3) throw new IOException("Could not inspect the local PostgreSQL cluster.");
        // The long-lived postgres process can inherit redirected output handles from pg_ctl on Windows.
        // pg_ctl waits for readiness; postgres writes its own diagnostics to the world log.
        var startInfo = Command(PgCtl, "start", "-w", "-D", PgData, "-l", Path.Combine(root, "postgres.log"),
            "-o", $"-h 127.0.0.1 -p {keys.Port} -c max_connections=300");
        using var start = Process.Start(startInfo) ?? throw new IOException("Could not start PostgreSQL.");
        await start.WaitForExitAsync();
        if (start.ExitCode != 0) throw new IOException("PostgreSQL failed to start. See " + Path.Combine(root, "postgres.log"));
        return true;
    }

    ProcessStartInfo HostInfo((Version Version, string Runtime) build, bool checkOnly)
    {
        var info = ServerCommand(Path.Combine(build.Runtime, "EveSharper.Host.dll"));
        info.Environment["EveSharper__StorePath"] = Store;
        info.Environment["EveSharper__StaticCachePath"] = Cache(build.Version);
        if (UsesLocalPlaintext(build.Runtime))
            info.Environment["EveSharper__LocalPlaintext"] = "true";
        else
        {
            info.Environment["EveSharper__ChatCertificatePath"] = Path.Combine(Certificates, "chat-cert.pem");
            info.Environment["EveSharper__ChatPrivateKeyPath"] = Path.Combine(Certificates, "chat-key.pem");
            info.Environment["EveSharper__GatewayCertificateDirectory"] = Certificates;
        }
        info.Environment["EveSharper__ServeImages"] = "true";
        if (Directory.Exists(Path.Combine(root, "portraits"))) info.Environment["EVESHARPER_AGENT_PORTRAITS"] = Path.Combine(root, "portraits");
        if (checkOnly) info.Environment["EveSharper__CheckStorageOnly"] = "true";
        return info;
    }

    public async Task Start(bool openClient, CancellationToken token, IPAddress? bindAddress = null,
        IReadOnlyList<string>? clientArguments = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        if (!Ready) throw new InvalidOperationException("Finish world setup before playing.");
        var local = LocalSettings;
        if (openClient && local == null)
            throw new InvalidOperationException("Local Play needs a server package with isolated local connections. Install the local plaintext package and finish world setup.");
        var clientBackend = local == null ? IPAddress.Loopback : RelayWire.HostAddress;
        var address = bindAddress ?? clientBackend;
        if (!IPAddress.IsLoopback(address) || (openClient && (!address.Equals(clientBackend) || (Running && !address.Equals(hostAddress)))))
            throw new InvalidOperationException("Stop the server before switching local connection settings.");
        bool alreadyRunning = Running;
        if (!Running)
        {
            playLock?.Dispose();
            playLock = Lock();
            try
            {
                var build = Active();
                if (local != null) await PrepareLocalClient(local, null, token);
                int[] requiredPorts = local != null ? RelayWire.Ports :
                    [443, 5222, 26000, 26001, 26002, 26003, 26004];
                var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Where(ep => (ep.Address.Equals(address) || (openClient && ep.Address.Equals(IPAddress.Loopback)) ||
                        ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)) && requiredPorts.Contains(ep.Port))
                    .Select(ep => ep.Port).Distinct().Order().ToArray();
                if (busy.Length != 0) throw new IOException("Another service is using local ports " + string.Join(", ", busy) + ". Close the other server before pressing Play.");
                ownsRunningDatabase = await StartDatabase(token);
                var info = HostInfo(build, false);
                info.Environment["EveSharper__GameBindHost"] = address.ToString();
                info.Environment["EveSharper__ChatBindHost"] = address.ToString();
                pipe = "EveSharper-Play-" + Guid.NewGuid().ToString("N");
                info.Environment["EveSharper__PlayShutdownPipe"] = pipe;
                info.RedirectStandardOutput = info.RedirectStandardError = true;
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var logs = new Queue<string>();
                void OnLine(object sender, DataReceivedEventArgs args)
                {
                    if (args.Data == null) return;
                    lock (logs) { if (logs.Count < 60) logs.Enqueue(args.Data); }
                    if (args.Data.Contains("Application started.", StringComparison.Ordinal)) ready.TrySetResult();
                    if (args.Data.Contains(" logged in from ", StringComparison.Ordinal)) progress.Report("Pilot logged in to Sharper.");
                    if (args.Data.Contains("Native chat authenticated and bound character ", StringComparison.Ordinal)) progress.Report("In-game chat connected.");
                }
                host = new Process { StartInfo = info, EnableRaisingEvents = true };
                host.OutputDataReceived += OnLine; host.ErrorDataReceived += OnLine;
                host.Exited += (_, _) => { lock (logs) ready.TrySetException(new IOException("Server stopped. " + string.Join(" ", logs))); };
                host.Start(); host.BeginOutputReadLine(); host.BeginErrorReadLine();
                await ready.Task.WaitAsync(TimeSpan.FromMinutes(3), token);
                hostAddress = address;
            }
            catch
            {
                try { await Stop(); }
                catch (Exception) when (Running)
                {
                    // This is the child we just started, before players could join.
                    host!.Kill(entireProcessTree:true);
                    await host.WaitForExitAsync();
                    await Stop();
                }
                throw;
            }
        }
        if (openClient)
        {
            if (localSession?.Playing == true) return;
            try
            {
                var previous = localSession;
                localSession = null;
                if (previous != null) await previous.DisposeAsync();
                localSession = await LocalPlaySession.Start(root, Dotnet, host!, progress, clientArguments ?? [], token);
            }
            catch { if (!alreadyRunning) await Stop(); throw; }
        }
    }

    public async Task Stop()
    {
        try
        {
            if (SupportsLocalPlay && localSession != null)
            {
                var session = localSession;
                localSession = null;
                await session.DisposeAsync();
            }
            if (Running && pipe != null)
            {
                using var signal = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.Asynchronous);
                await signal.ConnectAsync(3000);
                signal.Close();
                await host!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            }
        }
        finally
        {
            if (!Running)
            {
                host?.Dispose(); host = null; hostAddress = null;
                try { if (ownsRunningDatabase) await StopDatabase(); }
                finally { ownsRunningDatabase = false; playLock?.Dispose(); playLock = null; }
            }
        }
    }

    public Task<string> SeedMarket(CancellationToken token) => OfflineTool((build) =>
        ["seed-market", Store, Cache(build.Version)], token);

    public Task Import(string snapshot, CancellationToken token) => OfflineTool(build =>
        ["import-transfer", Store, "pilot", Cache(build.Version), Path.GetFullPath(snapshot)], token);

    async Task<string> OfflineTool(Func<(Version Version, string Runtime),string[]> arguments, CancellationToken token)
    {
        using var operation = Lock();
        var build = Active();
        bool startedDb = await StartDatabase(token);
        try { return await Tool(build.Runtime, arguments(build), token); }
        finally { if (startedDb) await StopDatabase(); }
    }
}
