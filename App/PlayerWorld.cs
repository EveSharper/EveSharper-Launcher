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

public sealed record WorldAccount(string Username, bool IsDisabled, string[]? Characters)
{
    public string DisplayName => IsDisabled ? Username + " (disabled)" : Username;
    public string[] CharacterRows => Characters ?? [];
}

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
    string Client => PlayerAssets.ClientIn(root);
    string Store => Path.Combine(root, "player.store");
    string PgData => Path.Combine(root, "pgdata");
    string Certificates => Path.Combine(root, "_local", "certs");
    string PgCtl => Path.Combine(Support, "postgres", "bin", "pg_ctl.exe");
    string Dotnet => Path.Combine(Support, "dotnet", "dotnet.exe");
    public LocalClientSettings? LocalSettings => servers.Read() is { } build
        ? LocalClientSettings.FromPackage(servers.Runtime(build.Folder)) : null;
    string Cache(Version version, bool managedOnly = false)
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
        var managed = Path.Combine(root, "cache", revision, "static.evescache");
        var loose = Path.Combine(root, "static.evescache");
        return !managedOnly && !File.Exists(managed) && File.Exists(loose) ? loose : managed;
    }
    record Keys(string Db, string Game, int Port);
    Process? host;
    bool sharedTls;
    public string? SharedAddress { get; private set; }
    internal string SharingHint => SharedAddress is not { } address ? "" : !sharedTls
        ? $"Friends can join {address} with TLS off."
        : "Friends can join with TLS on. Share a name or IP on your certificate and port 26000.";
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

    internal Task? ClientCompletion => SupportsLocalPlay ? localSession?.Completion : null;
    public bool Running => host is { HasExited: false };
    public bool ClientInstalled => File.Exists(Dotnet) && File.Exists(Path.Combine(root, ".evesharper-world")) &&
        File.ReadAllText(Path.Combine(root, ".evesharper-world")) == "EveSharper world 1" && PlayerAssets.HasClient(Client) && !SetupRemoval.Removed(root, false);
    public bool Ready => ClientInstalled && servers.Read() is { } build && File.Exists(Cache(build.Version)) &&
        File.Exists(Path.Combine(root, "ready-" + build.Version)) && HasDatabase && !SetupRemoval.Removed(root, true);
    internal bool HasDatabase => File.Exists(Store) && File.Exists(Path.Combine(root, "login.dat")) &&
        (File.Exists(Path.Combine(PgData, "PG_VERSION")) || SavedDatabaseMode(root) == "docker");
    internal string LoginPassword => ReadKeys().Game;
    string PasswordPath(string username)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.ToUpperInvariant())));
        string path = Path.Combine(root, "account-passwords", key + ".dat");
        PlayerAssets.CheckClientPath(root, path);
        return path;
    }

    internal bool HasPassword(string username) => File.Exists(PasswordPath(username)) ||
        (username.Equals("pilot", StringComparison.OrdinalIgnoreCase) && HasLegacyPassword);

    internal string? RevealPassword(string username)
    {
        if (!SupportsLocalPlay) return null;
        string path = PasswordPath(username);
        if (!File.Exists(path)) return username.Equals("pilot", StringComparison.OrdinalIgnoreCase) && HasLegacyPassword ? ReadKeys().Game : null;
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    void SavePassword(string username, string password)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        string path = PasswordPath(username);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = Encoding.UTF8.GetBytes(password);
        try { PlayerAssets.ReplaceClientFile(path, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    const string OwnerEmail = "pilot@localhost.invalid";
    string AccountRecord => Path.Combine(root, "local-accounts.json");
    internal string[] KnownAccounts => File.Exists(AccountRecord)
        ? JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(AccountRecord)) ?? []
        : Ready && File.Exists(Path.Combine(root, "login.dat")) ? ["pilot"] : [];
    internal bool HasLegacyPassword => File.Exists(Path.Combine(root, "login.dat")) && !File.Exists(Path.Combine(root, "account-setup-v2"));

    async Task<string[]> ListAccounts((Version Version, string Runtime) build, CancellationToken token)
    {
        var output = await Tool(build.Runtime, ["list-eve-accounts", Store, OwnerEmail], token);
        var accounts = System.Text.RegularExpressions.Regex.Matches(output, @"(?m)^\d+ (.+) GM=(?:True|False) disabled=False\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Select(match => match.Groups[1].Value).ToArray();
        PlayerAssets.ReplaceClientFile(AccountRecord, JsonSerializer.SerializeToUtf8Bytes(accounts));
        return accounts;
    }

    internal async Task<WorldAccount[]> ReadRoster(CancellationToken token)
    {
        string[] command = ["list-world-roster", Store];
        try
        {
            string output = Running ? await Tool(Active().Runtime, command, token) : await OfflineTool(_ => command, token);
            // Tools may print database startup messages before the JSON line.
            string? json = output.Split('\n').LastOrDefault(line => line.TrimStart().StartsWith('['));
            return JsonSerializer.Deserialize<WorldAccount[]>(json ?? throw new InvalidDataException("Sharper did not return the account list.")) ??
                throw new InvalidDataException("Sharper returned an empty response.");
        }
        catch (Exception ex) when (ex.Message.Contains("Select a launcher setup operation", StringComparison.OrdinalIgnoreCase))
        {
            return KnownAccounts.Select(name => new WorldAccount(name, false, null)).ToArray();
        }
    }

    internal async Task CreateAccount(string username, string password, CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, @"^[A-Za-z0-9_-]{1,64}\z"))
            throw new InvalidDataException("Use 1–64 letters, numbers, underscores or hyphens for your login.");
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("Enter a password for this account.");
        using var operation = Lock();
        var build = Active();
        bool started = await StartDatabase(token);
        try
        {
            var existing = await ListAccounts(build, token);
            if (existing.Contains(username, StringComparer.OrdinalIgnoreCase)) throw new IOException("That login already exists in this world.");
            var info = ServerCommand(Path.Combine(build.Runtime, "EveSharper.Tools.dll"), "create-eve-account", Store, OwnerEmail, username);
            info.Environment["EVESHARPER_EVE_PASSWORD"] = password;
            await Run(info, token);
            if (!(await ListAccounts(build, token)).Contains(username, StringComparer.OrdinalIgnoreCase))
                throw new IOException("Sharper could not confirm the new account.");
            try { SavePassword(username, password); }
            catch (Exception ex) { throw new IOException("The account was created, but Windows could not save its password on this PC.", ex); }
        }
        finally { if (started) await StopDatabase(); }
    }


    (Version Version, string Runtime) Active()
    {
        var active = servers.Read() ?? throw new InvalidOperationException("Install a server package first.");
        string runtime = servers.Runtime(active.Folder);
        if (!File.Exists(Path.Combine(runtime, "EveSharper.Tools.dll")))
            throw new InvalidDataException("This server release does not include player setup.");
        return (active.Version, runtime);
    }

    public static void InspectFolder(string root)
    {
        if (SetupRemoval.PendingRemoval(root)) throw new IOException("Finish the interrupted removal in Settings first.");
        var marker = Path.Combine(root, ".evesharper-world");
        PlayerAssets.CheckClientPath(root, marker);
        if (!Directory.Exists(root)) return;
        if (File.Exists(marker) && File.ReadAllText(marker) != "EveSharper world 1")
            throw new IOException("This installation uses an unknown world format.");
        if (!File.Exists(Path.Combine(root,"login.dat")) && (File.Exists(Path.Combine(root,"player.store")) ||
            Directory.Exists(Path.Combine(root,"pgdata")) || File.Exists(Path.Combine(root,DatabaseRecord))))
            throw new IOException("Found an existing database without its connection details. Its files have been kept.");
        if (File.Exists(marker))
        {
            string client = Path.Combine(root, "client");
            if (Directory.Exists(client) && !PlayerAssets.MatchesBuild(client) && !PlayerAssets.CanRepairMissingBuild(root, client))
                throw new IOException("This installation has an incomplete or different EVE client. Choose another folder to keep these files.");
            return;
        }
        if (Directory.Exists(Path.Combine(root, "client")) && !PlayerAssets.MatchesBuild(Path.Combine(root, "client")))
            throw new IOException("The existing client is incomplete or from a different build. Its files have been kept.");
        if (File.Exists(Path.Combine(root,PlayerAssets.Client.Name)) || File.Exists(Path.Combine(root,PlayerAssets.Sde.Name)) ||
            PlayerAssets.MatchesBuild(PlayerAssets.ClientIn(root)) || File.Exists(Path.Combine(root, "server", "active.json")) ||
            File.Exists(Path.Combine(root, "static.evescache")) || File.Exists(Path.Combine(root, "support-v1","dotnet","dotnet.exe")) ||
            File.Exists(Path.Combine(root, "downloads",PlayerAssets.Client.Name)) || File.Exists(Path.Combine(root, "downloads",PlayerAssets.Sde.Name)) ||
            FindPackage(root) != null || ServerInstallation.LooseServer(root) != null) return;
        string downloads = Path.Combine(root, "downloads");
        if (Directory.Exists(downloads))
        {
            PlayerAssets.CheckClientPath(root, downloads);
            if (Directory.EnumerateFiles(downloads, "evesharper-static-*.evescache", SearchOption.TopDirectoryOnly).Any()) return;
        }
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry is FileInfo && (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                (entry.Name.Equals(PlayerAssets.Client.Name, StringComparison.OrdinalIgnoreCase) ||
                 entry.Name.Equals(PlayerAssets.Sde.Name, StringComparison.OrdinalIgnoreCase) ||
                 entry.Name.Equals("static-cache-url.txt", StringComparison.OrdinalIgnoreCase) ||
                 (entry.Name.StartsWith("evesharper-static-", StringComparison.OrdinalIgnoreCase) && entry.Extension.Equals(".evescache", StringComparison.OrdinalIgnoreCase)))) continue;
            throw new IOException("This folder contains other files. Choose an empty folder or an existing EveSharper installation.");
        }
    }

    internal static string? FindPackage(string folder)
    {
        var releaseFolders = Directory.Exists(folder) ? Directory.GetDirectories(folder,"EveSharper-Server-*") : [];
        foreach (string dir in new[] { folder, Path.Combine(folder, "server"), Path.Combine(folder, "downloads") }.Concat(releaseFolders.OrderDescending()))
        {
            if (!Directory.Exists(dir)) continue;
            var files = Directory.GetFiles(dir, "EveSharper-Server-*-win-x64.zip");
            if (files.Length == 0) continue;
            var manifest = Path.Combine(dir, "evesharper-release.json");
            if (!File.Exists(manifest) || !File.Exists(manifest + ".sig"))
                throw new IOException("The server ZIP needs its release manifest and signature beside it.");
            using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
            string? name = document.RootElement.GetProperty("filename").GetString();
            return files.SingleOrDefault(p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase))
                ?? throw new IOException("The signed server ZIP named in the release manifest is missing.");
        }
        return null;
    }

    public static void Claim(string root)
    {
        InspectFolder(root);
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".evesharper-world");
        if (File.Exists(marker)) return;
        using var output = new StreamWriter(new FileStream(marker, FileMode.CreateNew));
        output.Write("EveSharper world 1");
    }

    FileStream Lock() => new(Path.Combine(root, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public async Task Prepare(CancellationToken token, string? portraits = null, string? databaseMode = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();

        var build = Active();
        var local = LocalClientSettings.FromPackage(build.Runtime) ?? throw new InvalidDataException("This server package requires legacy client setup. Install a release that supports isolated local play.");
        await EnsureSupport(token);
        var toolPath = Path.Combine(build.Runtime, "EveSharper.Tools.dll");
        var usage = await Run(Command(Dotnet, toolPath), token);
        if (!usage.Contains("setup-cache <cache-file>", StringComparison.Ordinal))
            throw new InvalidDataException("This server package does not support verified cache setup. Install an updated server package.");
        await CheckDatabaseMode(databaseMode, token);
        PlayerAssets.CheckInstallSpace(root, root, clientOnly: true);
        if (portraits != null && !Directory.Exists(Path.Combine(root,"portraits")))
        {
            progress.Report("Installing optional agent portraits…");
            await InstallPortraitPack(token, portraits);
        }
        await EnsureClient(token);
        progress.Report("Preparing the dedicated EVE client…");
        await PrepareLocalClient(local, token);
        progress.Report("Preparing the server’s game data…");
        string cache = Cache(build.Version, managedOnly: true);
        PlayerAssets.CheckClientPath(root, cache);
        await Run(Command(Dotnet, toolPath, "setup-cache", cache, root, Client), token);
        bool startedDb = await StartDatabase(token, databaseMode);
        try
        {
            progress.Report("Preparing your persistent world and pilot login…");
            await PrepareAccounts(build, token);
            await Run(HostInfo(build, checkOnly: true), token);
        }
        finally { if (startedDb) await StopDatabase(); }
        File.WriteAllText(Path.Combine(root, "ready-" + build.Version), "3724492");
        SetupRemoval.Installed(root, false);
        SetupRemoval.Installed(root, true);
    }

    async Task PrepareAccounts((Version Version, string Runtime) build, CancellationToken token)
    {
        string pending = Path.Combine(root, "account-owner.pending");
        if (!File.Exists(Store) || File.Exists(pending))
        {
            if (!File.Exists(pending)) File.WriteAllText(pending, "1");
            File.WriteAllText(Path.Combine(root, "account-setup-v2"), "1");
            var init = ServerCommand(Path.Combine(build.Runtime, "EveSharper.Tools.dll"), "create-identity", Store, OwnerEmail);
            init.Environment["EVESHARPER_IDENTITY_PASSWORD"] = ReadKeys().Game;
            try { await Run(init, token); }
            catch (IOException ex) when (ex.Message.Contains("is already taken", StringComparison.OrdinalIgnoreCase) &&
                ex.Message.Contains(OwnerEmail, StringComparison.OrdinalIgnoreCase)) { }
            File.Delete(pending);
        }
        await ListAccounts(build, token);
    }

    internal async Task AddPortraits(CancellationToken token)
    {
        using var operation = Lock();
        await InstallPortraitPack(token);
    }

    internal Task<WorldAssetCatalog> AssetCatalog(CancellationToken token) =>
        WorldAssetCatalog.Load(servers.Read() is { } build ? servers.Runtime(build.Folder) : null, root, progress, token);

    async Task InstallPortraitPack(CancellationToken token, string? existing = null)
    {
        var catalog = await AssetCatalog(token);
        string pack = catalog.Portraits is { } published
            ? await WorldAssetCatalog.Obtain(published, root, progress, token)
            : existing ?? Path.Combine(root, "portraits.zip");
        if (existing == null || catalog.Portraits != null || string.Equals(Path.GetDirectoryName(Path.GetFullPath(pack)), root, StringComparison.OrdinalIgnoreCase))
            PlayerAssets.CheckClientPath(root, pack);
        if (!File.Exists(pack)) throw new IOException("This server release has no portrait download. Place portraits.zip in the installation folder.");
        using var pinned = File.Open(pack, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (catalog.Portraits is { } verified) await WorldAssetCatalog.Verify(pinned, verified, token);
        await Task.Run(() => PlayerAssets.ExtractPortraits(pack, Path.Combine(root, "portraits"), token), token);
    }

    public async Task InstallClient(CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();

        PlayerAssets.CheckInstallSpace(root, root, clientOnly: true);
        await EnsureSupport(token);
        await EnsureClient(token);
        SetupRemoval.Installed(root, false);
    }

    async Task EnsureClient(CancellationToken token)
    {
        if (PlayerAssets.HasClient(Client)) return;
        string zip = await PlayerAssets.Obtain(PlayerAssets.Client, Path.Combine(root, "downloads"), root, progress, token);
        await Task.Run(() => PlayerAssets.ExtractClient(zip, Client, progress, token, PlayerAssets.CanRepairMissingBuild(root, Client)), token);
        if (!PlayerAssets.HasClient(Client)) throw new InvalidDataException("The selected installation is missing files for EVE build 3724492.");
    }

    [SupportedOSPlatform("windows")]
    internal async Task<JoinedClient> Join(WorldEndpoint endpoint, CancellationToken token,
        IReadOnlyList<string>? clientArguments = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        var local = new LocalClientSettings(endpoint.CryptoPack);
        FileStream? clientLock = null;
        try
        {
            Claim(root);
            clientLock = Lock();

            PlayerAssets.CheckInstallSpace(root, root, clientOnly: true);
            await EnsureSupport(token);
            await EnsureClient(token);
            await PrepareLocalClient(local, token);
            var session = await LocalPlaySession.Start(root, Dotnet, null, progress, clientArguments ?? [], token, endpoint);
            return new JoinedClient(session, clientLock);
        }
        catch { clientLock?.Dispose(); throw; }
    }

    Task PrepareLocalClient(LocalClientSettings settings, CancellationToken token)
    {
        string directory = File.Exists(Path.Combine(root, PlayerAssets.Client.Name)) ? root : Path.Combine(root, "downloads");
        return Task.Run(() => settings.Prepare(Client, directory, Path.Combine(Certificates, "evesharper-ca-cert.pem")), token);
    }

    public async Task ApplyClientSettings(CancellationToken token)
    {
        string marker = Path.Combine(root, ".evesharper-world");
        if (!File.Exists(marker) || File.ReadAllText(marker) != "EveSharper world 1" || !Directory.Exists(Client))
            throw new InvalidOperationException("Choose an existing EveSharper world with an installed client.");
        using var operation = Lock();
        var local = LocalSettings ?? throw new InvalidOperationException("This server package does not select the local client profile.");
        await PrepareLocalClient(local, token);
    }

    async Task EnsureSupport(CancellationToken token)
    {
        if (File.Exists(Dotnet)) return;
        progress.Report("Installing the .NET runtime…");
        string temp = Support + "." + Guid.NewGuid().ToString("N");
        try
        {
            await Task.Run(() =>
            {
                using var input = supportZip == null ? Assembly.GetExecutingAssembly().GetManifestResourceStream("player-support.zip")
                    ?? throw new FileNotFoundException("This launcher build is missing its player support archive.") : File.OpenRead(supportZip);
                ZipFile.ExtractToDirectory(input, temp);
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(Support)) Directory.Move(temp, Support);
                else
                {
                    foreach (string file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        string target = Path.Combine(Support, Path.GetRelativePath(temp, file));
                        PlayerAssets.CheckClientPath(root, target);
                        if (File.Exists(target)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(file, target);
                    }
                }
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
            if (File.Exists(Store) || Directory.Exists(PgData) || File.Exists(Path.Combine(root,DatabaseRecord)))
                throw new IOException("Restore login.dat for this existing database before continuing.");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var keys = new Keys(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
                "Es1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(), ((IPEndPoint)listener.LocalEndpoint).Port);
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

    Task<string> Tool(string runtime, string[] args, CancellationToken token)
    {
        var info = ServerCommand(Path.Combine(runtime, "EveSharper.Tools.dll"), args);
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
    string? probedRuntime, databaseOwner;
    bool packageManagesDatabase;
    const string DatabaseRecord = "postgres-world.json";

    internal static string? SavedDatabaseMode(string folder) => SetupRemoval.SavedDatabaseMode(folder);

    async Task<bool> CheckDatabaseMode(string? mode, CancellationToken token)
    {
        string runtime = Active().Runtime;
        if (runtime != probedRuntime)
        {
            using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(runtime, "appsettings.json")));
            if (config.RootElement.TryGetProperty("Launcher", out var launcher) && launcher.TryGetProperty("WorldDatabaseProtocol", out var protocol))
            {
                if (!protocol.TryGetInt32(out int version) || version != 1)
                    throw new InvalidDataException("This server package requires a newer launcher for database setup.");
                packageManagesDatabase = true;
            }
            else
            {
                // Unmodified upstream Tools advertises its commands; older player builds have no database commands.
                var info = Command(Dotnet, Path.Combine(runtime, "EveSharper.Tools.dll"));
                info.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(Dotnet)!;
                string usage = await Run(info, token);
                packageManagesDatabase = usage.Contains("database start [portable|docker]", StringComparison.Ordinal);
            }
            probedRuntime = runtime;
        }
        var saved = SavedDatabaseMode(root);
        if (saved != null && mode != null && saved != mode)
            throw new InvalidOperationException($"This world already uses {saved} PostgreSQL. Choose a new folder for a different database.");
        if (!packageManagesDatabase && (mode == "docker" || saved != "portable" || !File.Exists(PgCtl) ||
            File.Exists(Path.Combine(root, DatabaseRecord))))
            throw new InvalidOperationException("This server package cannot create a database. Place a Sharper release with database setup in your install folder.");
        return packageManagesDatabase;
    }

    Task<string> StopDatabase() => databaseOwner is { } runtime
        ? Tool(runtime, ["database", "stop", root], CancellationToken.None)
        : Run(Command(PgCtl, "stop", "-m", "fast", "-w", "-D", PgData), CancellationToken.None);

    async Task<bool> StartDatabase(CancellationToken token, string? mode = null)
    {
        if (await CheckDatabaseMode(mode, token))
        {
            string runtime = probedRuntime!;
            var args = mode == null ? new[] { "database", "start", root } : ["database", "start", mode, root];
            token.ThrowIfCancellationRequested();
            string result = await Tool(runtime, args, CancellationToken.None);
            if (result == "already-running") return false;
            if (result != "started") throw new InvalidDataException("Sharper did not confirm database startup.");
            databaseOwner = runtime;
            if (token.IsCancellationRequested) { await StopDatabase(); token.ThrowIfCancellationRequested(); }
            return true;
        }
        // Existing pre-package worlds keep their original binaries until their server is updated.
        databaseOwner = null;
        var keys = ReadKeys();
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
        ServerInstallation.UseHostConfiguration(info, build.Runtime);
        info.Environment["EveSharper__StorePath"] = Store;
        info.Environment["EveSharper__StaticCachePath"] = Cache(build.Version);
        if (LocalClientSettings.FromPackage(build.Runtime) is { } profile)
        {
            if (profile.ExplicitTlsSetting)
            {
                info.Environment["EveSharper__UseTls"] = "false";
                info.Environment["EveSharper__GatewayBindHost"] = RelayWire.HostAddress.ToString();
            }
            else info.Environment["EveSharper__LocalPlaintext"] = "true";
        }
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
        IReadOnlyList<string>? clientArguments = null, IPAddress? shareAddress = null, WorldSharing? sharing = null)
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
                if (shareAddress != null && (local == null || sharing?.Address != shareAddress.ToString()))
                    throw new InvalidOperationException("Choose a supported server package and a home network interface before sharing.");
                var build = Active();
                if (local != null) await PrepareLocalClient(local, token);
                int[] requiredPorts = local != null ? RelayWire.Ports :
                    [443, 5222, 26000, 26001, 26002, 26003, 26004];
                var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Where(ep => (ep.Address.Equals(address) || (openClient && ep.Address.Equals(IPAddress.Loopback)) ||
                        ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)) && requiredPorts.Contains(ep.Port))
                    .Select(ep => ep.Port).Distinct().Order().ToArray();
                if (busy.Length != 0) throw new IOException("Another service is using local ports " + string.Join(", ", busy) + ". Close the other server before pressing Play.");
                ownsRunningDatabase = await StartDatabase(token);
                if ((await ListAccounts(build, token)).Length == 0)
                    throw new InvalidOperationException("Create a game account under Accounts before starting this world.");
                var info = HostInfo(build, false);
                info.Environment["EveSharper__GameBindHost"] = address.ToString();
                info.Environment["EveSharper__ChatBindHost"] = address.ToString();
                var expectedListener = WorldSharing.ConfigureServer(info, sharing, shareAddress);
                bool listenerReady = false;
                pipe = "EveSharper-Play-" + Guid.NewGuid().ToString("N");
                info.Environment["EveSharper__PlayShutdownPipe"] = pipe;
                info.RedirectStandardOutput = info.RedirectStandardError = true;
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var logs = new Queue<string>();
                void OnLine(object sender, DataReceivedEventArgs args)
                {
                    if (args.Data == null) return;
                    lock (logs) { if (logs.Count < 60) logs.Enqueue(args.Data); }
                    if (expectedListener != null && args.Data == expectedListener) listenerReady = true;
                    if (args.Data.Contains("Application started.", StringComparison.Ordinal))
                    {
                        if (expectedListener != null && !listenerReady)
                            ready.TrySetException(new IOException("Sharper did not confirm the player connection. Install a server package with player connection support before sharing."));
                        else ready.TrySetResult();
                    }
                    if (args.Data.Contains(" logged in from ", StringComparison.Ordinal)) progress.Report("Pilot logged in to Sharper.");
                    if (args.Data.Contains("Native chat authenticated and bound character ", StringComparison.Ordinal)) progress.Report("In-game chat connected.");
                }
                host = new Process { StartInfo = info, EnableRaisingEvents = true };
                host.OutputDataReceived += OnLine; host.ErrorDataReceived += OnLine;
                host.Exited += (_, _) => { lock (logs) ready.TrySetException(new IOException("Server stopped. " + string.Join(" ", logs))); };
                host.Start(); host.BeginOutputReadLine(); host.BeginErrorReadLine();
                await ready.Task.WaitAsync(TimeSpan.FromMinutes(3), token);
                hostAddress = address;
                if (shareAddress != null && local != null)
                {
                    sharedTls = sharing!.RequireTls;
                    SharedAddress = $"{shareAddress}:26000";
                }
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
            if (localSession != null && await localSession.LaunchAnother(clientArguments ?? [], token)) return;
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
            SharedAddress = null; sharedTls = false;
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

    public async Task<string> ApplyMarketPreset(string id, CancellationToken token)
    {
        var catalog = await AssetCatalog(token);
        var preset = catalog.MarketPresets.SingleOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("This preset is no longer available for this world.");
        var path = await WorldAssetCatalog.Obtain(preset.File, root, progress, token);
        using var pinned = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await WorldAssetCatalog.Verify(pinned, preset.File, token);
        return await OfflineTool(build => ["apply-market-preset", Store, Cache(build.Version), preset.Id, path], token);
    }

    public Task Import(string account, string snapshot, CancellationToken token) => OfflineTool(build =>
        ["import-transfer", Store, account, Cache(build.Version), Path.GetFullPath(snapshot)], token);

    async Task<string> OfflineTool(Func<(Version Version, string Runtime),string[]> arguments, CancellationToken token)
    {
        using var operation = Lock();
        var build = Active();
        bool startedDb = await StartDatabase(token);
        try { return await Tool(build.Runtime, arguments(build), token); }
        finally { if (startedDb) await StopDatabase(); }
    }
}
