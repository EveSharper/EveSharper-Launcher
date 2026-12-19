using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

public sealed record WorldAccount(string Username, bool IsDisabled, string[]? Characters)
{
    public string DisplayName => IsDisabled ? Username + " (disabled)" : Username;
    public string[] CharacterRows => Characters ?? [];
}

// Who plays on the world: this PC only (local, published on a 127.x address) or players on other PCs (remote, only the
// player port). Maps to Sharper's world-setup options; certificate files are copied into the world folder first,
// because the container reads only that folder.
internal sealed record WorldMode(string Mode, string Listen, string? Address = null, int Port = 26000,
    string? CertificateFile = null, string? KeyFile = null)
{
    // start-client's relay holds 127.0.0.1 for the client, so a world on this PC publishes on another loopback address.
    internal const string LocalAddress = "127.0.0.2";
    internal static WorldMode Local(string? bind = null) => new("local", bind ?? LocalAddress);
    internal bool Remote => Mode != "local";

    // How world-setup last shared the world, read back from its sharper.env, which is the one record of it that the
    // window and the command line share: the window shows it and Play keeps it unless the player changes it there. It
    // names who reaches the world, not the certificate, which stays as world-setup left it.
    internal static WorldMode Saved(SharperEnv env)
    {
        if (env.Mode == "local") return Local(env.Bind);
        var link = WorldConnectionLink.Parse(env.Connection ?? "") ?? throw new InvalidDataException("sharper.env has no valid player connection link.");
        return new(link.Tls ? "remote-tls" : "remote-plaintext", env.Bind ?? link.Address, link.Address,
            int.TryParse(env.PlayerPort, out int port) ? port : link.Port);
    }

    // The address a shared world listens on when none is named, as the window does: the address players enter when it is
    // one of this PC's network addresses, else this PC's only network address; null when that cannot be told.
    internal static string? DefaultListen(string? address, IReadOnlyCollection<IPAddress> network) =>
        IPAddress.TryParse(address, out var named) && network.Contains(named) ? named.ToString()
            : network.Count == 1 ? network.First().ToString() : null;

    internal void Validate()
    {
        if (Mode is not ("local" or "remote-tls" or "remote-plaintext")) throw new InvalidDataException("Choose local, remote-tls or remote-plaintext.");
        if (!IPAddress.TryParse(Listen, out var listen)) throw new InvalidDataException("Name the listen address as an IP address.");
        if (!Remote && (listen.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !IPAddress.IsLoopback(listen)))
            throw new InvalidDataException("Local play publishes Sharper on a 127.x.x.x address.");
        if (!Remote && listen.Equals(IPAddress.Loopback))
            throw new InvalidDataException("Local play cannot publish Sharper on 127.0.0.1: the EVE client's relay listens there. Use 127.0.0.2.");
        if (Remote && string.IsNullOrWhiteSpace(Address)) throw new InvalidDataException("Name the address players enter.");
        if (Port is < 1 or > 65535) throw new InvalidDataException("Choose a player port between 1 and 65535.");
        // Playing on this PC, start-client's relay listens on 127.0.0.1 at the world's ports; a player listener on every
        // address or on 127.0.0.1 at one of them would leave the host unable to play its own world.
        if (Remote && ClientRoute.WorldPorts.Contains(Port) &&
            (listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.IPv6Any) || listen.Equals(IPAddress.Loopback) || listen.Equals(IPAddress.IPv6Loopback)))
            throw new InvalidDataException($"A player listener on {Listen} port {Port} takes the port the EVE client's relay needs on 127.0.0.1, so this PC " +
                "could not play the world. Listen on this PC's network address (--listen), or choose a port outside 5222 and 26000-26003.");
        if ((CertificateFile == null) != (KeyFile == null)) throw new InvalidDataException("Select both the certificate and its private key.");
        if (CertificateFile != null && Mode != "remote-tls") throw new InvalidDataException("A certificate is used only with remote-tls.");
    }

    internal IEnumerable<string> Options()
    {
        yield return "--mode"; yield return Mode;
        yield return "--listen"; yield return Listen;
        if (!Remote) yield break;
        yield return "--address"; yield return Address!;
        yield return "--port"; yield return Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Mode != "remote-tls") yield break;
        bool supplied = CertificateFile != null;
        yield return "--cert-mode"; yield return supplied ? "existing" : "generate";
        if (!supplied) yield break;
        yield return "--cert-file"; yield return "/world/" + PlayerWorld.SuppliedCertificate;
        yield return "--key-file"; yield return "/world/" + PlayerWorld.SuppliedKey;
    }
}

internal sealed record PrepareOptions(WorldMode Mode, bool InstallDocker = false, string? StaticCache = null, string? Sde = null);

// One install folder: the EVE client, Sharper's source, its native tools and the Compose world. The window and the
// command line both drive the world only through this class.
internal sealed class PlayerWorld
{
    [SupportedOSPlatformGuard("windows")]
    internal static bool SupportsLocalPlay =>OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    internal const string PlatformNotice = "Local Play requires the Windows x64 client and verified Windows isolation on this build.";
    internal const string SuppliedCertificate = "player-certificate.pem", SuppliedKey = "player-key.pem";
    const string OwnerEmail = "pilot@localhost.invalid";
    static readonly HttpClient SharedHttp = new(new HttpClientHandler { UseCookies = false, UseDefaultCredentials = false }) { Timeout = TimeSpan.FromMinutes(10) };
    // GitHub's API and Sharper's archives; checks answer with their own.
    internal HttpClient Http { get; init; } = SharedHttp;

    readonly string root;
    readonly StepLines progress;
    readonly string? supportZip;
    readonly ICommandRunner commands;
    readonly DockerEngine docker;
    // Every EVE client this launcher opened from this folder, one start-client each. The first start-client from the folder
    // (in this launcher process or another) holds the relay and starts every client; it stays until the last one exits.
    readonly List<ClientSession> sessions = [];
    TaskCompletionSource? clientsClosed;
    Exception? clientFailure;
    IDisposable? clientLock;

    // steps: where an install's step rows go (the window's rows); without it they go to progress as lines.
    internal PlayerWorld(string folder, IProgress<string> progress, string? supportZip = null, ICommandRunner? commands = null, DockerEngine? docker = null,
        IProgress<IReadOnlyList<StepRow>>? steps = null)
    {
        root = Path.GetFullPath(folder);
        // While install steps run side by side, each one's text goes to its row; otherwise a line as it is.
        this.progress = new StepLines(progress, steps ?? new StepRowLines(progress));
        this.supportZip = supportZip;
        // What the programs print goes to the install's log; the status line shows the launcher's own step text.
        Log = new ToolLog(root);
        this.commands = new LoggedCommands(commands ?? SystemCommands.Instance, Log);
        this.docker = docker ?? DockerEngine.ForThisPC(this.progress, Log);
    }

    internal ToolLog Log { get; }

    // How long each step of the last install from this folder took (Prepare), also of one that failed; null before one.
    internal IReadOnlyList<StepRow>? LastInstall { get; private set; }

    internal string Root => root;
    internal string WorldFolder => Path.Combine(root, "world");
    // This launcher's own runtime, unpacked from its player support archive; an install from the earlier launcher keeps
    // that launcher's runtime in OldInstall.SupportFolder, which start-client is never given.
    internal const string RuntimeFolder = "launcher-runtime";
    string Support => Path.Combine(root, RuntimeFolder);
    internal string Client => PlayerAssets.ClientIn(root);
    string Downloads => Path.Combine(root, "downloads");
    string Cache => Path.Combine(WorldFolder, "static.evescache");
    string ReadyMarker => Path.Combine(root, SetupRemoval.ReadyFile);
    string Dotnet => Path.Combine(Support, "dotnet", "dotnet.exe");
    internal SharperSource Source => SharperSource.Load(root);
    // The source shown to the player (source show, world status, Settings): before anything is installed, the Sharper zip
    // in the folder, which the install builds, else the folder's source.
    internal SharperSource Shown => Source.IsMain && InstalledSharper == null && SharperZip.Find(root) is { } zip ? SharperSource.FromZip(zip) : Source;
    // The world's sharper.env, made this folder's own first (Own): every Compose command reads it through here.
    internal SharperEnv? Env => Own(make: false).Env;
    NativeTools Tools => new(commands, Dotnet, Path.Combine(root, NativeTools.Folder));

    string SdkDotnet => Path.Combine(root, NativeTools.SdkFolder, "dotnet.exe");

    // Completes when the last EVE client this launcher opened from this folder has closed; null while none is open.
    internal Task? ClientCompletion { get { lock (sessions) return clientsClosed?.Task; } }
    internal bool ClientsOpen { get { lock (sessions) return sessions.Count != 0; } }
    public bool Running { get; private set; }
    public bool ClientInstalled => SetupRemoval.Claimed(root) && PlayerAssets.HasClient(Client) && !SetupRemoval.Removed(root, false);
    internal bool Configured => File.Exists(Path.Combine(WorldFolder, "sharper.env")) && File.Exists(Cache) && File.Exists(ReadyMarker);
    public bool Ready => ClientInstalled && Configured && !SetupRemoval.Removed(root, true);
    internal string? ConnectionLink => Env is { Mode: "remote" } env ? env.Connection : null;
    // The sharing world-setup last gave this world (WorldMode.Saved); null before the world is set up.
    internal WorldMode? SavedMode => Env is { } env ? WorldMode.Saved(env) : null;

    // ----- Docker, source, image and tools -----

    internal Task<DockerState> DockerStatus(CancellationToken token) => docker.Detect(token);
    internal Task EnsureDocker(bool install, CancellationToken token) => docker.Ensure(install, token);
    internal Task InstallDocker(CancellationToken token) => docker.Install(token);
    internal Task StartDocker(CancellationToken token) => docker.Start(token);

    internal void SetSource(SharperSource source)
    {
        if (source.Folder != null) SharperSource.CheckTree(source.Folder);
        Claim(root);
        source.Save(root);
    }

    // Downloads the source again: the Sharper commit this folder runs, or main's newest for a folder that runs none yet.
    internal async Task<string> FetchSource(CancellationToken token)
    {
        Claim(root);
        using var operation = Lock();
        return (await BuildSourceHeld(token, again: true)).Folder;
    }

    // The commit of Sharper's main this folder runs: the recorded one, else the one its tools or its fetched tree name (an
    // install from before the launcher recorded it); null before the first install.
    internal SharperCommit? InstalledSharper => SharperCommit.Load(root) ??
        SharperSource.MainCommitIn(SharperSource.BuiltFrom(Path.Combine(root, NativeTools.Folder))) ??
        SharperSource.MainCommitIn(SharperSource.BuiltFrom(Path.Combine(root, SharperSource.FetchedFolder)));

    // The source this folder builds from: the player's own choice, or Sharper's main at the commit installed here.
    // Null when it runs main and nothing is installed yet.
    SharperSource? Building => Source is { IsMain: true } main ? InstalledSharper is { } installed ? main.At(installed) : null : Source;

    string SourceFolder => Source.Current(root) ?? throw new InvalidOperationException("Fetch Sharper's source first (EveSharper.Launcher source fetch).");

    // The tree to build from: the source this folder builds, fetched again when the folder holds another source's tree (a
    // source the player has since changed). A folder that runs main and has nothing installed yet takes main's newest
    // commit and records it; one that has keeps its commit until the player accepts an update. Callers hold the lock.
    async Task<(SharperSource Source, string Folder)> BuildSourceHeld(CancellationToken token, bool again = false)
    {
        // A new install builds the Sharper source zip the player put in its folder, as the player's own source.
        if (Source.IsMain && InstalledSharper == null && await Task.Run(() => SharperZip.Find(root), token) is { } zip)
        {
            var chosen = SharperSource.FromZip(zip);
            chosen.Save(root);
            progress.Report("Installing " + chosen.Describe + " from this folder.");
        }
        SharperCommit? newest = null;
        var source = Building ?? SharperSource.Main.At(newest = await SharperSource.Main.Newest(Http, token));
        string folder = (again ? null : source.Fetched(root)) ?? await source.Fetch(root, Http, progress, token);
        if (newest != null)
        {
            newest.Save(root);
            progress.Report("Installed Sharper's main at " + newest.Describe + ".");
        }
        return (source, folder);
    }

    // Main's newest commit when it is not the one this folder runs; null when the folder runs another source, has no
    // Sharper installed yet, or main has not moved.
    // For a folder built from a source zip: the newer Sharper source zip the player has since put in the folder (an older
    // one, such as the zip it was built from, is not offered), else main's newest commit when it is another than the
    // zip's and dated after it, else null.
    internal async Task<SharperUpdate?> CheckSharperUpdate(CancellationToken token)
    {
        var source = Source;
        if (source.Zip != null) return await Task.Run(() => ZipUpdate(source), token) ?? await MainAfterZip(source, token);
        if (!source.IsMain || InstalledSharper is not { } installed) return null;
        var newest = await SharperSource.Main.Newest(Http, token);
        return newest.Commit == installed.Commit ? null : SharperUpdate.OfMain(installed, newest);
    }

    SharperUpdate? ZipUpdate(SharperSource installed)
    {
        var newer = SharperZip.In(root).Where(zip => SharperZip.Sha256Of(zip) != installed.ZipSha256).Select(SharperZip.Read)
            .Where(zip => zip.Made > installed.ZipMade).ToArray();
        return newer switch
        {
            [] => null,
            [var zip] => new SharperUpdate(installed.Describe, null, zip),
            _ => throw new InvalidDataException(SharperZip.TwoZips(newer.Select(zip => zip.File))),
        };
    }

    // Sharper's main for a folder built from a source zip. GitHub's answer is only an offer: a check that fails (no
    // network, or Sharper's repository still private) offers nothing and reports nothing.
    async Task<SharperUpdate?> MainAfterZip(SharperSource installed, CancellationToken token)
    {
        SharperCommit newest;
        try { newest = await SharperSource.Main.Newest(Http, token); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
        return newest.Commit != installed.ZipCommit && newest.Date > installed.ZipMade ? SharperUpdate.OfZipToMain(installed, newest) : null;
    }

    internal Task UpdateSharper(SharperUpdate update, CancellationToken token) =>
        update.Newest is { } newest ? UpdateSharper(newest, token) : UpdateSharper(update.Zip!, token);

    // Updates the folder to a newer commit of Sharper's main the player accepted. A folder built from a source zip
    // follows main from then on.
    internal Task UpdateSharper(SharperCommit newest, CancellationToken token)
    {
        if (!Source.IsMain && Source.Zip == null)
            throw new InvalidOperationException("This folder builds " + Source.Describe + "; choose Sharper's main to update it (source set --main).");
        return Update(SharperSource.Main.At(newest), () => Source.IsMain && InstalledSharper?.Commit == newest.Commit,
            () => { newest.Save(root); SharperSource.Main.Save(root); }, "main at " + newest.Describe, token);
    }

    // Updates a folder built from a source zip to the other Sharper source zip the player put in it and accepted.
    internal Task UpdateSharper(SharperZip zip, CancellationToken token)
    {
        if (Source.Zip == null) throw new InvalidOperationException("This folder builds " + Source.Describe + "; only an installation built from a source zip takes another zip as an update.");
        var next = SharperSource.FromZip(zip);
        return Update(next, () => Source.ZipSha256 == zip.Sha256, () => next.Save(root), next.Describe, token);
    }

    async Task Update(SharperSource next, Func<bool> installed, Action record, string describe, CancellationToken token)
    {
        Claim(root);
        using var operation = Lock();
        if (installed()) return;
        using var turn = await Exclusive(token);
        await UpdateHeld(await StoppedWorld("updating Sharper", token), next, record, describe, copyFirst: true, token);
    }

    // The world's sharper.env once its world is stopped (Docker started when needed); null for a folder hosting no world.
    // Callers hold the world's queue.
    async Task<SharperEnv?> StoppedWorld(string before, CancellationToken token)
    {
        if (Env is not { } env) return null;
        await docker.Ensure(false, token);
        if ((await RefreshStatus(token)).Running) throw new InvalidOperationException("Stop the world before " + before + ".");
        await ReleaseSessionHeld(env);
        Roster = null;
        return env;
    }

    // The steps of the last update (or restore) of Sharper from this folder, also of one that failed; null before one.
    internal IReadOnlyList<StepRow>? LastUpdate { get; private set; }

    // An update's steps, one row each with its time like the install's: the world copy (copyFirst, for a world with a
    // database), the source, the tools and, for a world set up here, its image. The source, the tools and the image are
    // built beside the installed ones and replace them only once every step has passed, so a failed update keeps the
    // working version and a failed world copy stops the update before anything is replaced; then record names the new
    // version. Callers hold the folder's lock and pass the stopped world's sharper.env (StoppedWorld).
    async Task UpdateHeld(SharperEnv? env, SharperSource next, Action record, string describe, bool copyFirst, CancellationToken token)
    {
        string? database = copyFirst && env != null ? WorldCopy.Database(WorldFolder) : null;
        string staging = Path.Combine(root, UpdateFolder), tools = Path.Combine(staging, NativeTools.Folder);
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        string? source = null;
        var steps = new List<InstallStep>();
        if (database != null) steps.Add(new(InstallPlan.WorldCopy, [], stepToken => CopyWorld(env!, database, stepToken)));
        steps.Add(new(InstallPlan.Source, [], async stepToken => source = await next.Fetch(staging, Http, progress, stepToken)));
        steps.Add(new(InstallPlan.Tools, [InstallPlan.Source], async stepToken =>
        {
            await EnsureSupport(stepToken);
            await EnsureSdk(stepToken);
            await NativeTools.Build(commands, SdkDotnet, source!, next.Identity, tools, progress, stepToken);
        }));
        if (env != null)
            steps.Add(new(InstallPlan.Image, [InstallPlan.Tools], stepToken => BuildImageFrom(new ComposeStack(docker.Cli, source!, WorldFolder), stepToken)));
        var run = new InstallRun(steps, progress);
        try
        {
            progress.Report("Updating Sharper to " + describe + "…");
            try { await run.Run(token); }
            finally
            {
                LastUpdate = run.Times;
                Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} Sharper update timing ({describe})");
                foreach (string row in InstallRun.Table(LastUpdate)) Log.Write(row);
            }
            ReplaceFolders((source!, Path.Combine(root, SharperSource.FetchedFolder)), (tools, Path.Combine(root, NativeTools.Folder)));
            record();
            progress.Report("Sharper updated to " + describe + ".");
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    // The world copy an update takes first: the world's database is started for it and stopped again (the world is stopped).
    async Task CopyWorld(SharperEnv env, string database, CancellationToken token)
    {
        var stack = Stack;
        try
        {
            progress.Report("Starting the world's database…");
            await commands.Checked(stack.StartDatabase(env), "Starting the world's database", token);
            var source = Source;
            SharperCommit? commit = source.IsMain ? InstalledSharper : null;
            string description = source.IsMain ? "Sharper's main" + (commit is { } at ? " at commit " + at.Describe : "") : source.Describe;
            await new WorldCopy(commands, docker.Cli, stack, env, progress).Take(database, source, commit, description, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new IOException("The world could not be copied, so Sharper was not updated and nothing was replaced. " + error.Message, error);
        }
        finally { await commands.Run(stack.StopDatabase(env), CancellationToken.None); }
    }

    // The world copy the last accepted update took; null before one.
    internal WorldCopyRecord? LastCopy => WorldCopy.Read(WorldFolder);

    // Puts back the world copy the last accepted update took: reinstalls the Sharper the world ran then (its commit of
    // main, or its source zip, which must still be in the folder as it was), restores the copy into a new database,
    // points player.store at it, then drops the database it replaces. Returns the copy.
    internal async Task<WorldCopyRecord> RestoreCopy(CancellationToken token)
    {
        Claim(root);
        using var operation = Lock();
        var copy = LastCopy ?? throw new InvalidOperationException("This folder holds no world copy. One is taken each time you accept a Sharper update.");
        if (Env == null) throw new InvalidOperationException("This folder hosts no world to restore the copy into. Set up the world first (world setup).");
        var copied = copy.SharperSource;
        SharperSource next;
        Func<bool> installed;
        Action record;
        if (copied.IsMain)
        {
            var commit = copy.Commit ?? throw new InvalidDataException("The world copy names Sharper's main without its commit, so its Sharper cannot be installed again.");
            next = SharperSource.Main.At(commit);
            installed = () => Source.IsMain && InstalledSharper?.Commit == commit.Commit;
            record = () => { commit.Save(root); SharperSource.Main.Save(root); };
        }
        else
        {
            if (copied.Zip is { } zip && (!File.Exists(zip) || SharperZip.Sha256Of(zip) != copied.ZipSha256))
                throw new FileNotFoundException($"The world copy was taken with {copy.Description}, and that zip is no longer in this folder as it was ({zip}). " +
                    "Put it back, then restore again. Nothing was changed.");
            next = copied;
            installed = () => Source == copied;
            record = () => copied.Save(root);
        }
        using var turn = await Exclusive(token);
        var env = (await StoppedWorld("restoring its copy", token))!;
        if (!installed()) await UpdateHeld(env, next, record, copy.Description, copyFirst: false, token);
        var stack = Stack;
        progress.Report("Starting the world's database…");
        await commands.Checked(stack.StartDatabase(env), "Starting the world's database", token);
        try { await new WorldCopy(commands, docker.Cli, stack, env, progress).Put(copy, token); }
        finally { await commands.Run(stack.StopDatabase(env), CancellationToken.None); }
        progress.Report("Restored the world copy from " + copy.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
            ", with " + copy.Description + ".");
        return copy;
    }

    // Where an update builds before it replaces the installed source and tools.
    internal const string UpdateFolder = "sharper-update";

    // Puts each prepared folder in place of its target: the targets move aside first, and when one move fails every
    // folder goes back where it was.
    internal static void ReplaceFolders(params (string Next, string Target)[] moves)
    {
        var undo = new Stack<Action>();
        var old = new List<string>();
        try
        {
            foreach (var (next, target) in moves)
            {
                if (Directory.Exists(target))
                {
                    string aside = target + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(target, aside);
                    old.Add(aside);
                    undo.Push(() => Directory.Move(aside, target));
                }
                Directory.Move(next, target);
                undo.Push(() => Directory.Move(target, next));
            }
        }
        catch
        {
            while (undo.Count != 0) undo.Pop()();
            throw;
        }
        foreach (var aside in old) Directory.Delete(aside, true);
    }
    ComposeStack Stack => new(docker.Cli, SourceFolder, WorldFolder);
    // The world's Compose project, recorded the first time it is needed for setup, before world-setup runs.
    string Project => Own(make: true).Record!.Project;

    // The world's Compose project record and its sharper.env, made this folder's own: every Compose command reads them
    // through here. The record is made for a new world (make) and for a world from before it, and sharper.env is
    // rewritten to name the record's project and this folder (SHARPER_WORLD, which Compose mounts).
    // - A world from before the record that was set up to the end, or whose server alone was removed, keeps the database
    //   its sharper.env names. A world whose setup never finished holds no player data yet: it gets a new database, so it
    //   never meets a leftover database of its folder's earlier name, made by a deleted install with another password.
    // - A copied folder (the folder its sharper.env names still holds this world's project) gets a project of its own and
    //   is set up again, so removing the copy's data never deletes the original's. A moved folder (that folder is gone,
    //   or holds another world) keeps its project, so its database stays with it.
    (WorldProject? Record, SharperEnv? Env) Own(bool make)
    {
        var env = SharperEnv.Read(WorldFolder);
        var record = WorldProject.Read(WorldFolder);
        var read = record;
        if (record == null)
        {
            if (env == null && !make) return (null, null);
            record = env != null && (File.Exists(ReadyMarker) || SetupRemoval.Removed(root, true))
                ? new(env.Project, env.Project == ComposeStack.ProjectFor(WorldFolder) ? ComposeStack.FullFolder(WorldFolder)
                    : env.World is { } named && !IsHere(named) ? Full(named) : "")
                : WorldProject.New(WorldFolder);
        }
        if ((env != null ? env.World : record.MadeIn) is { Length: > 0 } last && !IsHere(last) && Holds(last, record.Project))
        {
            // Not set up until world setup has run for the new project; the marker goes first, so a rewrite that fails
            // leaves the copy unready and found again.
            File.Delete(ReadyMarker);
            record = WorldProject.New(WorldFolder);
        }
        if (record != read) record.Write(WorldFolder);
        if (env == null) return (record, null);
        // A line an earlier launcher wrote quoted is put back as Sharper writes it, even when its value is already right.
        var changes = SharperEnv.Misformatted(WorldFolder);
        if (env.World is { } world && !IsHere(world)) changes["SHARPER_WORLD"] = ComposeStack.FullFolder(WorldFolder);
        if (env.Project != record.Project) changes["COMPOSE_PROJECT_NAME"] = record.Project;
        if (changes.Count == 0) return (record, env);
        SharperEnv.Rewrite(WorldFolder, changes);
        return (record, SharperEnv.Read(WorldFolder));
    }

    // A path in full, or empty when it is no path.
    static string Full(string path)
    {
        try { return ComposeStack.FullFolder(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    // Whether a path names this world folder (also through a link or another drive letter for it).
    bool IsHere(string path)
    {
        string here = ComposeStack.FullFolder(WorldFolder), there = Full(path);
        return there.Equals(here, StringComparison.OrdinalIgnoreCase) || SameFolder(here, there);
    }

    // Whether another world folder holds the world of this project: its record names it, or, with no record yet, its
    // sharper.env does.
    static bool Holds(string world, string project)
    {
        string folder = Full(world);
        if (folder.Length == 0) return false;
        try { return (WorldProject.Read(folder)?.Project ?? SharperEnv.Read(folder)?.Project) == project; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    // Whether two paths reach one folder (a link or another drive letter for it): a file made in one shows in the other.
    static bool SameFolder(string here, string there)
    {
        if (there.Length == 0 || !Directory.Exists(there)) return false;
        string probe = Path.Combine(here, ".same-folder-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(probe, []);
        try { return File.Exists(Path.Combine(there, Path.GetFileName(probe))); }
        finally { File.Delete(probe); }
    }

    internal async Task BuildImage(CancellationToken token)
    {
        await docker.Ensure(false, token);
        string source;
        Claim(root);
        using (Lock()) source = (await BuildSourceHeld(token)).Folder;
        using var turn = await Exclusive(token);
        if (Env is { } env) await ReleaseSessionHeld(env);
        await BuildImageFrom(new ComposeStack(docker.Cli, source, WorldFolder), token);
    }

    // How long a build that could not reach an image registry waits before its one more try.
    internal TimeSpan RegistryRetry { get; init; } = TimeSpan.FromSeconds(10);

    // Builds Sharper's image. A build that failed on reaching a registry or a package feed (Docker Desktop's network
    // dropping a lookup or a connection for a moment) is tried once more; any other failure is reported as it is.
    async Task BuildImageFrom(ComposeStack stack, CancellationToken token)
    {
        var build = stack.SetupBuild(Project);
        var result = await ToolLog.Step(progress, "Building Sharper's image…", () => commands.Run(build, token));
        if (result.ExitCode != 0 && UnreachedNetwork(result.Output))
        {
            progress.Report("The image build could not reach the network; trying once more…");
            await Task.Delay(RegistryRetry, token);
            result = await ToolLog.Step(progress, "Building Sharper's image…", () => commands.Run(build, token));
        }
        if (result.ExitCode != 0) throw new IOException(result.Failure("Building Sharper's image"));
    }

    static bool UnreachedNetwork(string output) =>
        new[] { "no such host", "i/o timeout", "TLS handshake timeout", "connection reset by peer", "Temporary failure in name resolution" }
            .Any(sign => output.Contains(sign, StringComparison.OrdinalIgnoreCase));

    // Builds Sharper's tools on this PC from the fetched source with the pinned .NET SDK; needs no Docker.
    internal async Task BuildTools(CancellationToken token)
    {
        Claim(root);
        using var operation = Lock();
        await BuildToolsHeld(token);
    }

    // Callers hold the folder's lock.
    async Task BuildToolsHeld(CancellationToken token)
    {
        await EnsureSupport(token);
        var (source, folder) = await BuildSourceHeld(token);
        await EnsureSdk(token);
        await NativeTools.Build(commands, SdkDotnet, folder, source.Identity, Path.Combine(root, NativeTools.Folder), progress, token);
    }

    // The pinned SDK archive; checks use a small one.
    internal PlayerAssets.Archive SdkArchive { get; init; } = NativeTools.Sdk;

    // Before every build the SDK archive kept in downloads is checked against its pinned SHA-256 and the unpacked SDK
    // against the archive, file by file with nothing added; an SDK that differs is unpacked again, into a folder only
    // this user can open, so no SDK anyone changed in the install folder ever runs.
    async Task EnsureSdk(CancellationToken token)
    {
        string zip = await PlayerAssets.Obtain(SdkArchive, Downloads, null, progress, token);
        string folder = Path.Combine(root, NativeTools.SdkFolder);
        if (Directory.Exists(folder))
        {
            progress.Report("Checking the .NET SDK against its archive…");
            if (await Task.Run(() => NativeTools.Unpacked(zip, folder), token)) return;
            progress.Report("The .NET SDK in this folder differs from its archive; unpacking it again…");
            string old = folder + ".old-" + Guid.NewGuid().ToString("N");
            Directory.Move(folder, old);
            Directory.Delete(old, true);
        }
        else progress.Report("Unpacking the .NET SDK that builds Sharper's tools…");
        string temp = folder + "." + Guid.NewGuid().ToString("N");
        try
        {
            PrivateAccess.Folder(temp);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, temp), token);
            if (!File.Exists(Path.Combine(temp, "dotnet.exe"))) throw new InvalidDataException("The .NET SDK archive has no dotnet.exe.");
            Directory.Move(temp, folder);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    // ----- Game data and client -----

    internal async Task BuildStaticCache(string? sde, string? client, CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException("build-static-cache runs only on 64-bit Windows.");
        Claim(root);
        using var operation = Lock();
        await BuildStaticCacheHeld(sde, client, token);
    }

    // Callers hold the folder's lock.
    async Task BuildStaticCacheHeld(string? sde, string? client, CancellationToken token)
    {
        await EnsureNativeTools(token);
        sde ??= await PlayerAssets.Obtain(PlayerAssets.Sde, Downloads, root, progress, token);
        client ??= Client;
        if (!PlayerAssets.HasClient(client)) throw new InvalidOperationException("Install the EVE client first; the static cache is built from it.");
        PrivateAccess.Folder(WorldFolder);
        await Tools.BuildStaticCache(Path.GetFullPath(sde), Path.GetFullPath(client), Cache, progress, token);
        // Nothing reads the static data export once the cache is built; a later rebuild downloads it again.
        if (File.Exists(Cache)) PlayerAssets.DiscardDownload(sde);
    }

    // Uses a static.evescache built elsewhere, for example on another Windows PC.
    internal void ImportStaticCache(string file)
    {
        Claim(root);
        using var operation = Lock();
        CopyStaticCache(file);
    }

    // Callers hold the folder's lock.
    void CopyStaticCache(string file)
    {
        if (!File.Exists(file)) throw new FileNotFoundException("No static cache at " + file);
        PrivateAccess.Folder(WorldFolder);
        string temp = Cache + "." + Guid.NewGuid().ToString("N");
        try { File.Copy(file, temp); File.Move(temp, Cache, true); }
        finally { File.Delete(temp); }
    }

    // Callers hold the folder's lock. Steps of one install that run side by side and each need the tools (the tools
    // step, and a client found in place, which the tools check) share one build of them.
    Task EnsureNativeTools(CancellationToken token)
    {
        lock (toolsGate) return toolsBuild is { IsCompleted: false } running ? running : toolsBuild = EnsureNativeToolsOnce(token);
    }

    readonly object toolsGate = new();
    Task? toolsBuild;

    async Task EnsureNativeToolsOnce(CancellationToken token)
    {
        await EnsureSupport(token);
        // Tools built from another source than the one this folder builds (a source the player has since changed) are built again.
        if (!Tools.Present || Building is not { } source || SharperSource.BuiltFrom(Path.Combine(root, NativeTools.Folder)) != source.Identity) await BuildToolsHeld(token);
    }

    // Everything a player who only connects needs besides the client: the runtime, Sharper's source and its tools.
    internal async Task InstallPlayerTools(CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();
        await EnsureNativeTools(token);
    }

    // source: a client archive file or an http(s) URL the player names; a URL is tried before the pinned sources.
    public async Task InstallClient(CancellationToken token, string? source = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();
        PlayerAssets.CheckInstallSpace(root, root, clientOnly: true, ClientArchive);
        await EnsureSupport(token);
        await EnsureClient(token, source);
        SetupRemoval.Installed(root, false);
    }

    // An EVE client folder the player already has anywhere on this PC, such as their own EVE install, used in place (no copy,
    // no move) once Sharper's check-dev-client passes it, and recorded for this install folder. Its files are the player's:
    // removal only forgets it. A folder that is a link, or holds the install folder, is refused.
    public async Task UseClient(string folder, CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"{folder} does not exist.");
        if (ClientFinder.Holds(folder, root))
            throw new InvalidDataException($"{folder} holds this install folder. Choose the EVE client's own folder (the one with tq in it).");
        ClientFinder.CheckChosen(folder);
        if (!PlayerAssets.MatchesBuild(folder))
            throw new InvalidDataException($"{folder} is not EVE build 3724492 (its tq\\start.ini names build {PlayerAssets.BuildOf(folder) ?? "none"}).");
        if (PlayerAssets.MissingFiles(folder) is { Count: > 0 } missing)
            throw new InvalidDataException($"{folder} is missing {string.Join(", ", missing)}.");
        Claim(root);
        using var operation = Lock();
        if (ClientsOpen || SetupRemoval.OpenClients(root) != null) throw new InvalidOperationException("Close EVE before choosing another client.");
        await EnsureNativeTools(token);
        progress.Report($"Checking the EVE client in {folder}…");
        await PrepareClient(folder, false, token);
        ClientFinder.Record(root, folder);
        SetupRemoval.Installed(root, false);
        progress.Report($"Using the EVE client in {folder}.");
    }

    // The pinned client archive; checks use a small one.
    internal PlayerAssets.Archive ClientArchive { get; init; } = PlayerAssets.Client;

    // A client the player already put in the install folder is used, never downloaded again: an unpacked client folder in
    // place (no copy, no move) once Sharper's check-dev-client passes it, else a client archive under any name once its
    // SHA-256 matches, unpacked. A client found but not usable (another build, missing or changed files, an archive with
    // other contents) is named and nothing is downloaded; only a folder holding no client downloads it. Callers hold the
    // folder's lock. A client archive file the player names is used when its SHA-256 matches, else named.
    async Task EnsureClient(CancellationToken token, string? source = null)
    {
        if (PlayerAssets.HasClient(Client)) return;
        // A client the player chose outside the folder is theirs: nothing is unpacked into it or downloaded in its place.
        if (ClientFinder.Chosen(root))
            throw new InvalidDataException($"The EVE client you chose, {Client}, is not there or is not a complete EVE build 3724492, so nothing was installed. " +
                "Choose it again (client use <folder>, or Use a client folder in Settings), or remove the client to install one in this folder.");
        var sourceUrl = source == null ? null : PlayerAssets.DownloadUrl(source);
        if (source != null && sourceUrl == null)
        {
            progress.Report($"Checking {source}…");
            if (!File.Exists(source)) throw new FileNotFoundException($"{source} does not exist.", source);
            if (!await PlayerAssets.Matches(ClientArchive, source, token))
                throw new InvalidDataException($"{source} is not the EVE client archive: its size or SHA-256 differs from the pinned {ClientArchive.Name}, so it was not used.");
            await Extract(source);
            return;
        }
        progress.Report("Looking for an EVE client already in this folder…");
        var found = await Task.Run(() => ClientFinder.Scan(root, ClientArchive), token);
        var problems = new List<string>();
        if (found.Clients.Count != 0) await EnsureNativeTools(token);
        foreach (string folder in found.Clients)
        {
            string name = ClientFinder.Relative(root, folder);
            if (PlayerAssets.MissingFiles(folder) is { Count: > 0 } missing)
            {
                problems.Add($"{name} is missing {string.Join(", ", missing)}.");
                continue;
            }
            progress.Report($"Checking the EVE client in {name}…");
            try { await PrepareClient(folder, false, token); }
            catch (Exception error) when (error is InvalidDataException or IOException)
            {
                problems.Add($"{name}: {error.Message}");
                continue;
            }
            ClientFinder.Record(root, folder);
            progress.Report($"Using the EVE client found in {name}.");
            return;
        }
        problems.AddRange(found.Rejected.Select(rejected => rejected.Reason));
        foreach (string archive in found.Archives)
        {
            string name = ClientFinder.Relative(root, archive);
            progress.Report($"Checking {name}…");
            if (!await PlayerAssets.Matches(ClientArchive, archive, token))
            {
                problems.Add($"{name} has the EVE client archive's size but other contents (its SHA-256 differs).");
                continue;
            }
            progress.Report($"Using the EVE client archive found in {name}.");
            await Extract(archive);
            return;
        }
        if (problems.Count != 0)
            throw new InvalidDataException("The EVE client in this folder cannot be used, so nothing was downloaded. " + string.Join(" ", problems) +
                " Replace or remove these files, then try again.");
        await Extract(await PlayerAssets.Obtain(ClientArchive, Downloads, root, progress, token, sourceUrl));

        async Task Extract(string zip)
        {
            await Task.Run(() => PlayerAssets.ExtractClient(zip, Client, progress, token, PlayerAssets.CanRepairMissingBuild(root, Client)), token);
            if (!PlayerAssets.HasClient(Client)) throw new InvalidDataException("The selected installation is missing files for EVE build 3724492.");
            // The launcher's own download of the archive (33 GB) goes once every file of it is in the client folder at its
            // size: nothing reads it again, and a repair downloads it again, checked part by part. An archive the player
            // put anywhere in the folder, downloads included, stays.
            if (await Task.Run(() => PlayerAssets.Unpacked(zip, Client, token), token)) PlayerAssets.DiscardDownload(zip);
        }
    }

    // Points the client at start-client's relay with Sharper's configure-client (remote: a player listener).
    internal async Task ConfigureClient(bool remote, CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        Claim(root);
        using var operation = Lock();
        await PrepareClient(Client, remote, token);
    }

    // configure-client, then check-dev-client, which checks the client's files against its build's whole manifest; a
    // client an earlier launcher or Sharper's legacy setup-client changed is put back with restore-client and configured
    // again, and must then pass. Callers hold the folder's lock.
    async Task PrepareClient(string client, bool remote, CancellationToken token)
    {
        if (!PlayerAssets.HasClient(client)) throw new InvalidOperationException("Install the EVE client first.");
        await EnsureNativeTools(token);
        try
        {
            await Tools.ConfigureClient(client, remote, token);
            if (await Tools.CheckClient(client, token) is null) return;
        }
        catch (IOException) { }
        await Tools.RestoreClient(client, progress, token);
        await Tools.ConfigureClient(client, remote, token);
        if (await Tools.CheckClient(client, token) is { } reasons)
            throw new InvalidDataException("Sharper's check-dev-client still refuses this EVE client after restore-client. " + reasons);
    }

    // restore-client on its own, for the command line.
    internal async Task RestoreClient(CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        if (!PlayerAssets.HasClient(Client)) throw new InvalidOperationException("Install the EVE client first.");
        Claim(root);
        using var operation = Lock();
        await EnsureNativeTools(token);
        await Tools.RestoreClient(Client, progress, token);
    }

    // Takes back the read permission start-client keeps for the client's AppContainer on the client folder.
    internal async Task RevokeClient(CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        if (ClientsOpen) throw new InvalidOperationException("Close EVE first.");
        if (!PlayerAssets.HasClient(Client)) return;
        Claim(root);
        using var operation = Lock();
        await EnsureNativeTools(token);
        progress.Report(await Tools.Revoke(Client, token));
    }

    // Converts an install the earlier launcher made, once; false when there is none to convert.
    internal bool AdoptOldInstall() => Directory.Exists(root) && OldInstall.Adopt(root, progress);

    bool CanRevoke => Tools.Present && PlayerAssets.HasClient(Client) && File.Exists(Dotnet);

    // Earlier launchers ran the client in their own AppContainer; take back what they granted, once per folder.
    internal Task ReleaseOldContainer(CancellationToken token = default) => ReleaseOldContainer(false, token);

    // start-client's kept grant on the client folder recorded the folder's access list from before the grant, the old
    // container's entry included, and a start-client that finds the list changed writes that record back. So the kept
    // grant goes first (start-client --revoke puts the list back exactly and deletes the record), then the old entries,
    // and the next start-client records the list without them. With such a record and no tools yet, the release waits
    // for the first client start, which builds the tools before it.
    async Task ReleaseOldContainer(bool revoked, CancellationToken token)
    {
        // A folder the released launcher still uses keeps its container's grants until it is this launcher's alone.
        if (!SupportsLocalPlay || !SetupRemoval.Marked(root) || File.Exists(Path.Combine(root, OldClientContainer.DoneFile))) return;
        if (!revoked && File.Exists(OldClientContainer.StartClientRecord(Client)))
        {
            if (!CanRevoke) return;
            progress.Report(await Tools.Revoke(Client, token));
        }
        await Task.Run(() =>
        {
            if (OperatingSystem.IsWindows()) OldClientContainer.Release(root, Client, Path.Combine(root, OldInstall.SupportFolder, "dotnet"), progress);
        }, token);
    }

    // start-client grants the client's AppContainer read on the whole client folder, so that folder must hold the
    // client only, never the install folder with the world, the source and the downloads beside it.
    void CheckClientFolder()
    {
        if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(Client)).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This installation keeps the EVE client's files directly in the install folder, next to the world. " +
                "Move the client into a folder named client inside it, so the client is given only its own folder, then try again.");
    }

    // ----- World setup -----

    internal async Task SetupWorld(WorldMode mode, CancellationToken token)
    {
        mode.Validate();
        Claim(root);
        using var operation = Lock();
        await SetupWorldHeld(mode, token);
    }

    // Callers hold the folder's lock. An install that has just built the image does not build it again.
    async Task SetupWorldHeld(WorldMode mode, CancellationToken token, bool buildImage = true)
    {
        // A converted install brings the static cache the earlier launcher built; it is copied in as cache import would.
        if (!File.Exists(Cache) && OldInstall.StaticCache(root) is { } earlier)
        {
            progress.Report($"Using the static cache the earlier launcher built ({Path.GetRelativePath(root, earlier)})…");
            CopyStaticCache(earlier);
        }
        if (!File.Exists(Cache))
            throw new InvalidOperationException("The world has no static.evescache yet. Build it (cache build) or copy one in (cache import <file>).");
        await docker.Ensure(false, token);
        using var turn = await Exclusive(token);
        if ((await RefreshStatus(token)).Running) throw new InvalidOperationException("Stop the world before changing its setup.");
        if (Env is { } current) await ReleaseSessionHeld(current);
        Roster = null;
        // world-setup writes the database password and TLS key here: the folder is this user's alone, also in an
        // install that a shared folder holds, and a world set up before this launcher becomes so.
        PrivateAccess.Folder(WorldFolder);
        if (mode.CertificateFile != null)
        {
            File.Copy(mode.CertificateFile, Path.Combine(WorldFolder, SuppliedCertificate), true);
            File.Copy(mode.KeyFile!, Path.Combine(WorldFolder, SuppliedKey), true);
        }
        var stack = new ComposeStack(docker.Cli, (await BuildSourceHeld(token)).Folder, WorldFolder);
        string project = Project;
        if (buildImage) await BuildImageFrom(stack, token);
        await ToolLog.Step(progress, "Configuring the world…", () => commands.Checked(stack.WorldSetup(project, mode.Options()), "Sharper's world-setup", token));
        var env = Env ?? throw new InvalidDataException("world-setup did not write sharper.env.");
        // A world the earlier launcher kept in this folder moves into this one before Sharper first opens it. The move
        // is committed only once the world is ready; a setup that fails after it takes the moved copy back.
        var kept = OldInstall.PendingMove(root);
        var move = kept != null ? new OldWorldMove(commands, docker.Cli, root, stack, env, progress) : null;
        bool moved = false;
        try
        {
            if (move != null)
            {
                await move.Run(OldWorldMove.Locate(root, kept!, OldWorldMove.Programs), token);
                moved = true;
            }
            await ToolLog.Step(progress, "Preparing the world database…", () => commands.Checked(stack.PrepareStore(env), "Sharper's prepare-store", token));
            await PrepareOwner(stack, env, token);
            // The world is ready here: a converted folder becomes this launcher's alone before the move is final, so
            // the released launcher never hosts the old copy beside the moved one.
            OldInstall.Commit(root);
            move?.Commit();
        }
        catch (Exception error) when (moved && OldInstall.PendingMove(root) != null)
        {
            var failure = await move!.RollBack(error);
            if (failure == error) throw;
            throw failure;
        }
        finally { await commands.Run(stack.StopDatabase(env), CancellationToken.None); }
        PlayerAssets.ReplaceClientFile(ReadyMarker, Encoding.ASCII.GetBytes(env.Project));
        SetupRemoval.Installed(root, true);
    }

    // The launcher keeps one management identity per world; every EVE login it creates belongs to it. A saved owner
    // password is used again, so a world whose database is new (a copied install's) gets the identity it names.
    async Task PrepareOwner(ComposeStack stack, SharperEnv env, CancellationToken token)
    {
        string path = Path.Combine(root, "owner.dat");
        bool saved = File.Exists(path);
        string password = saved ? Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(path)))
            : "Es1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var result = await commands.Run(stack.Tool(env, new Dictionary<string, string> { ["EVESHARPER_IDENTITY_PASSWORD"] = password },
            "create-identity", ComposeStack.StoreInContainer, OwnerEmail), token);
        if (result.ExitCode != 0 && !result.Output.Contains("already taken", StringComparison.OrdinalIgnoreCase))
            throw new IOException(result.Failure("Sharper's create-identity"));
        if (!saved) PrivateAccess.ReplaceFile(path, Protect(password));
    }

    // The whole first-time setup the Install button runs: Docker, source, client, image, tools, game data, world, client
    // settings, side by side where one does not need another (InstallPlan.Prepare). Each step's time goes to the
    // install's log and to LastInstall, also when the install fails.
    public async Task Prepare(PrepareOptions options, CancellationToken token)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        options.Mode.Validate();
        Claim(root);
        using var operation = Lock();
        // The world's Compose project is recorded before any step runs, so the steps side by side all use the one name.
        _ = Project;
        var work = new PrepareWork(this, options);
        // The steps write beside each other, so the space all of them need is checked before any starts: the client's
        // download and unpacked files, the static data export when the game data is built here, and the .NET SDK.
        PlayerAssets.CheckInstallSpace(root, root, clientOnly: !work.DownloadsStaticData, ClientArchive, besides: SdkBytes());
        var run = new InstallRun(InstallPlan.Prepare(work), progress);
        try { await run.Run(token); }
        finally
        {
            LastInstall = run.Times;
            Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} install timing");
            foreach (string row in InstallRun.Table(LastInstall)) Log.Write(row);
        }
    }

    // The .NET SDK's archive and unpacked files, when the folder has not unpacked it yet.
    long SdkBytes()
    {
        if (Directory.Exists(Path.Combine(root, NativeTools.SdkFolder))) return 0;
        string zip = Path.Combine(Downloads, SdkArchive.Name);
        return SdkArchive.UnpackedBytes + (File.Exists(zip) ? 0 : SdkArchive.Bytes - ArchiveDownload.OnDisk(zip));
    }

    // Prepare's steps on this folder. The caller holds the folder's lock for all of them.
    sealed class PrepareWork(PlayerWorld world, PrepareOptions options) : IInstallWork
    {
        string? source, sde = options.Sde;
        // The game data is built here (not copied in, not already there, not brought by a converted install).
        readonly bool buildsGameData = options.StaticCache == null && !File.Exists(world.Cache) && OldInstall.StaticCache(world.root) == null;
        internal bool DownloadsStaticData => buildsGameData && options.Sde == null;

        public Task Docker(CancellationToken token) => world.docker.Ensure(options.InstallDocker, token);
        public async Task Source(CancellationToken token) => source = (await world.BuildSourceHeld(token, again: true)).Folder;
        public Task Runtime(CancellationToken token) => world.EnsureSupport(token);

        public async Task StaticData(CancellationToken token)
        {
            if (DownloadsStaticData) sde = await PlayerAssets.Obtain(PlayerAssets.Sde, world.Downloads, world.root, world.progress, token);
        }

        public async Task Client(CancellationToken token)
        {
            await world.EnsureClient(token);
            SetupRemoval.Installed(world.root, false);
        }

        // Built only when missing or from another source: a client found in place has them built for its check.
        public Task Tools(CancellationToken token) => world.EnsureNativeTools(token);
        public Task Image(CancellationToken token) => world.BuildImageFrom(new ComposeStack(world.docker.Cli, source!, world.WorldFolder), token);

        // World setup copies in a converted install's earlier static cache, so none is built for it.
        public async Task GameData(CancellationToken token)
        {
            if (options.StaticCache != null) world.CopyStaticCache(options.StaticCache);
            else if (buildsGameData) await world.BuildStaticCacheHeld(sde, null, token);
        }

        public Task World(CancellationToken token) => world.SetupWorldHeld(options.Mode, token, buildImage: false);
        public Task ClientSettings(CancellationToken token) => world.PrepareClient(world.Client, options.Mode.Remote, token);
    }

    // Re-runs world-setup when the window's sharing choice no longer matches the world.
    internal async Task ApplyMode(WorldMode mode, CancellationToken token)
    {
        var env = Env;
        bool remote = env?.Mode == "remote";
        bool same = env != null && remote == mode.Remote && (remote
            ? env.PlayerPort == mode.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) && env.Bind == mode.Listen &&
              WorldConnectionLink.Parse(env.Connection ?? "") is { } link && link.Address == mode.Address && link.Tls == (mode.Mode == "remote-tls")
            : env.Bind == mode.Listen);
        // A newly chosen certificate or key differs from the copies world-setup was given.
        bool FileMatches(string chosen, string copy) => File.Exists(copy) && File.ReadAllBytes(chosen).AsSpan().SequenceEqual(File.ReadAllBytes(copy));
        if (same && mode.CertificateFile != null)
            same = FileMatches(mode.CertificateFile, Path.Combine(WorldFolder, SuppliedCertificate)) && FileMatches(mode.KeyFile!, Path.Combine(WorldFolder, SuppliedKey));
        if (!same) await SetupWorld(mode, token);
    }

    // ----- Running the world -----

    internal async Task<StackStatus> RefreshStatus(CancellationToken token)
    {
        if (Env is not { } env || Source.Current(root) == null) { Running = false; return new(false, false, "not set up"); }
        var result = await commands.Run(Stack.Status(env), token);
        var status = result.ExitCode == 0 ? ComposeStack.ParseStatus(result.Output) : new StackStatus(false, false, "unknown: " + result.Reason);
        Running = status.Running;
        return status;
    }

    internal async Task StartWorld(CancellationToken token)
    {
        if (!Configured || SetupRemoval.Removed(root, true)) throw new InvalidOperationException("Finish world setup before starting the world.");
        var env = Env!;
        await docker.Ensure(false, token);
        if (!(Roster ?? await ReadRoster(token)).Any(a => !a.IsDisabled))
            throw new InvalidOperationException("Create a game account under Accounts before starting this world.");
        // No session of this process starts or ends while the world starts, and world.lock tells launchers in other processes
        // that a world action runs, so their session's end leaves the world's database running.
        using var turn = await Exclusive(token);
        using var operation = FolderLock();
        if (env.Mode == "local" && IPAddress.TryParse(env.Bind, out var bind) && !(await RefreshStatus(token)).Running)
        {
            var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(ep => (ep.Address.Equals(bind) || ep.Address.Equals(IPAddress.Any)) && ClientRoute.WorldPorts.Contains(ep.Port))
                .Select(ep => ep.Port).Distinct().Order().ToArray();
            if (busy.Length != 0) throw new IOException($"Another program uses ports {string.Join(", ", busy)} on {bind}. Close it before starting the world.");
        }
        // The session hands the database over to the world: its Tools container goes before Compose starts the world, and
        // the database it started keeps running for the world's server.
        await ReleaseSessionHeld(env, stopDatabase: false);
        try { await ToolLog.Step(progress, "Starting the world…", () => commands.Checked(Stack.Up(env), "Starting the world", token)); }
        catch
        {
            // What the failed start left running is what the window shows, never "World running" from before.
            Running = false;
            try { await RefreshStatus(CancellationToken.None); }
            catch (Exception error) { Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} Reading the world's state after a failed start failed: {error.Message}"); }
            throw;
        }
        Running = true;
        progress.Report(env.Mode == "remote" ? "World online. Players connect with " + env.Connection : $"World online on {env.Bind}.");
    }

    // Starts the world if needed and opens an EVE client on it through Sharper's start-client. With a client already open,
    // this opens another one: its own start-client, which joins the first one's relay.
    [SupportedOSPlatform("windows")]
    public async Task<ClientSession> Play(CancellationToken token, IReadOnlyList<string>? clientArguments = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        if (!Ready) throw new InvalidOperationException("Finish world setup before playing.");
        if (!(await RefreshStatus(token)).Running) await StartWorld(token);
        var env = Env!;
        // A world shared with other PCs publishes only its player port; this PC joins through it like any player.
        var route = env.Mode == "remote"
            ? ClientRoute.Listener(WorldConnectionLink.Parse(env.Connection ?? "") ?? throw new InvalidDataException("sharper.env has no valid player connection link."))
            : ClientRoute.Local(env.Bind ?? WorldMode.LocalAddress);
        return await OpenClient(route, clientArguments ?? [], holdFolder: false, token);
    }

    // Opens one client with start-client. The first client of a set prepares the client (configure-client, and
    // restore-client when needed). A Connect set holds clients.lock until its last client closes, so other launcher
    // actions on the folder wait, and a Connect from another launcher process to the same world joins the set.
    [SupportedOSPlatform("windows")]
    async Task<ClientSession> OpenClient(ClientRoute route, IReadOnlyList<string> extra, bool holdFolder, CancellationToken token)
    {
        CheckClientFolder();
        string target = string.Join(' ', route.Options());
        bool first;
        lock (sessions)
        {
            first = sessions.Count == 0;
            if (!first && route != openRoute) throw new InvalidOperationException("Close EVE before opening a client on another world.");
        }
        using var operation = FolderLock();
        // Connect clients open from this folder, in this process or another launcher process.
        string? open = SetupRemoval.OpenClients(root);
        if (open != null && !holdFolder) throw new IOException(SetupRemoval.ClientsOpenMessage);
        if (open != null && open != target) throw new InvalidOperationException("Close EVE before opening a client on another world.");
        FileStream? held = holdFolder && clientLock == null ? SetupRemoval.HoldClients(root, open == null ? target : null) : null;
        FileStream? slotLock = null;
        try
        {
            if (holdFolder ? open == null : first)
            {
                await EnsureNativeTools(token);
                await ReleaseOldContainer(token);
                await PrepareClient(Client, route.Remote, token);
            }
            else await EnsureNativeTools(token);
            (int slot, slotLock) = TakeSlot();
            var plan = await Tools.Plan(Client, route, extra, slot, token);
            var session = await ClientSession.Start(commands, Tools.StartClient(Client, route, extra, slot), plan.Program, progress, token,
                startLimit: ClientStartLimit);
            // The slot's settings profile is free again once its client has exited, also while its start-client stays for
            // the clients that joined its relay.
            var slotHeld = slotLock;
            slotLock = null;
            _ = session.ClientExited.ContinueWith(_ => slotHeld.Dispose(), TaskScheduler.Default);
            lock (sessions)
            {
                if (sessions.Count == 0) { clientsClosed = new(TaskCreationOptions.RunContinuationsAsynchronously); clientFailure = null; openRoute = route; }
                sessions.Add(session);
                if (held != null) { clientLock = held; held = null; }
            }
            _ = Observe(session);
            return session;
        }
        finally { held?.Dispose(); slotLock?.Dispose(); }
    }

    // The lowest client slot that no open client from this folder holds, in this launcher process or another. A slot is a
    // lock file held while its client runs, so two clients never share a settings profile (NativeTools.ProfileFor), and a
    // launcher that ends frees its slots with it. Callers hold world.lock.
    (int Slot, FileStream Held) TakeSlot()
    {
        for (int slot = 1; slot <= MaxClients; slot++)
        {
            try { return (slot, new FileStream(Path.Combine(root, $"client-slot-{slot}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { }
        }
        throw new IOException($"{MaxClients} EVE clients are open from this folder. Close one, then try again.");
    }

    const int MaxClients = 64;

    // How long a start-client may take to say its client started (ClientSession.StartLimit).
    internal TimeSpan ClientStartLimit { get; init; } = ClientSession.StartLimit;

    ClientRoute? openRoute;

    async Task Observe(ClientSession session)
    {
        Exception? failure = null;
        try { await session.Completion; }
        catch (Exception error) { failure = error; }
        TaskCompletionSource? closed = null;
        IDisposable? held = null;
        lock (sessions)
        {
            sessions.Remove(session);
            clientFailure ??= failure;
            failure = clientFailure;
            if (sessions.Count == 0) { closed = clientsClosed; clientsClosed = null; held = clientLock; clientLock = null; openRoute = null; }
        }
        held?.Dispose();
        if (closed == null) return;
        if (failure != null) closed.TrySetException(failure);
        else closed.TrySetResult();
    }

    // Closes every game this launcher opened from this folder; the world keeps running. Stopping the first start-client
    // closes every client that joined its relay, also those another launcher process opened.
    internal async Task CloseClient()
    {
        ClientSession[] open;
        Task? all;
        lock (sessions) { open = [.. sessions]; all = clientsClosed?.Task; }
        await Task.WhenAll(open.Select(session => session.Close()));
        if (all != null)
            try { await all; }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
    }

    public async Task Stop()
    {
        await CloseClient();
        if (Env is { } env && Source.Current(root) != null)
        {
            using var turn = await Exclusive(CancellationToken.None);
            await ReleaseSessionHeld(env);
            await ToolLog.Step(progress, "Stopping the world…", () => commands.Checked(Stack.Down(env), "Stopping the world", CancellationToken.None));
        }
        Running = false;
    }

    internal async Task<string> Logs(int lines, CancellationToken token) =>
        Env is { } env ? (await commands.Run(Stack.Logs(env, lines), token)).Output : "";

    // ----- Accounts -----

    string PasswordPath(string username) => PasswordFile(root, username);

    // Where an account's password is saved, protected for this Windows user; the earlier launcher used the same place.
    internal static string PasswordFile(string root, string username)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.ToUpperInvariant())));
        string path = Path.Combine(root, "account-passwords", key + ".dat");
        PlayerAssets.CheckClientPath(root, path);
        return path;
    }

    internal bool HasPassword(string username) => File.Exists(PasswordPath(username));

    internal string? RevealPassword(string username)
    {
        if (!SupportsLocalPlay || !File.Exists(PasswordPath(username))) return null;
        byte[] bytes = Unprotect(File.ReadAllBytes(PasswordPath(username)));
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static byte[] Unprotect(byte[] secured)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        return ProtectedData.Unprotect(secured, null, DataProtectionScope.CurrentUser);
    }

    internal static byte[] Protect(string secret)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        byte[] bytes = Encoding.UTF8.GetBytes(secret);
        try { return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    string AccountRecord => Path.Combine(root, "local-accounts.json");
    internal string[] KnownAccounts => File.Exists(AccountRecord) ? JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(AccountRecord)) ?? [] : [];

    // ----- The world's containers for this launcher session -----

    // Account actions run their Tools command in a container that is already up (docker exec), with the world's database
    // already running: the running world's own Sharper container, or else the session's idle Tools container
    // (ComposeStack.StartTools), whose start also starts the database, once per session. The window begins the session in
    // the background when it opens on a set-up world (OpenSession), a command at its first account action. EndSession
    // removes the container and stops the database again when the window closes or the command ends, unless the world
    // itself runs then or another launcher action holds world.lock (a world start in another launcher process).
    // Starting the world hands the database over (its session's container goes unless another launcher's session uses it,
    // the database stays); stopping, rebuilding or removing the world ends the session first (ReleaseSessionHeld). A
    // session's start and end and those world steps take turns in the world folder's queue (Exclusive), shared by every
    // PlayerWorld of this process; a session's end leaves the containers running while another launcher uses them
    // (launcher-session.lock).
    // A Tools container already up with the database (another launcher's, or one a launcher ended hard left) is taken
    // over, never started a second time.
    sealed class ToolsSession(SharperEnv env)
    {
        internal readonly SharperEnv Env = env;
        internal readonly CancellationTokenSource End = new();
        // Its start, shared by every action; true when the world's server takes the commands. Null until started, and
        // again when the session's containers went, so the next action starts them once more.
        internal Task<bool>? Ready;
        // The session started or took over its container, and so the database: it removes and stops them at its end.
        internal bool Held;
        // This launcher's share of launcher-session.lock while it holds the containers (SessionShare).
        internal FileStream? Share;
    }

    readonly object sessionGate = new();
    ToolsSession? session;

    // The queue of each world folder, one for the whole process.
    static readonly Dictionary<string, SemaphoreSlim> queues = new(StringComparer.OrdinalIgnoreCase);

    // Waits for the world folder's turn: held while a session starts or ends, and while the world starts, stops, is
    // rebuilt or removed, so none of them runs beside another.
    async Task<IDisposable> Exclusive(CancellationToken token)
    {
        SemaphoreSlim queue;
        lock (queues) if (!queues.TryGetValue(root, out queue!)) queues[root] = queue = new(1, 1);
        await queue.WaitAsync(token);
        return new Turn(queue);
    }

    sealed class Turn(SemaphoreSlim queue) : IDisposable
    {
        int ended;
        public void Dispose() { if (Interlocked.Exchange(ref ended, 1) == 0) queue.Release(); }
    }

    string ToolsSettingsFile => Path.Combine(root, "launcher-tools.yaml");

    // Every launcher process that holds a session's containers holds launcher-session.lock shared, from before it starts or
    // takes over the Tools container until its session ends; a launcher ending its session opens it alone (SessionAlone)
    // before it removes the container and stops the database, so it never takes them from another launcher using them.
    string SessionLockFile => Path.Combine(root, "launcher-session.lock");

    // This launcher's share, once another launcher's end of its session (which holds the file alone for a moment) is done.
    async Task<FileStream> SessionShare(CancellationToken token)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new(SessionLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && waited.Elapsed < TimeSpan.FromMinutes(2)) { await Task.Delay(100, token); }
        }
    }

    // The file opened alone, or null when another launcher holds a share: its session uses the containers.
    FileStream? SessionAlone()
    {
        try { return new(SessionLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    // Whether a session has begun that EndSession has not ended.
    internal bool HasSession { get { lock (sessionGate) return session != null; } }

    // Begins the session in the background for a set-up world whose Docker engine runs, and returns at once; callers at
    // the same time share the one start. A failure is shown by the first action that needs the database, which starts the
    // session again.
    internal void OpenSession()
    {
        if (!Configured || SetupRemoval.Removed(root, true) || Env == null) return;
        var started = CurrentSession(background: true).Ready!;
        _ = started.ContinueWith(failed => failed.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    // The session, with its start begun (again, after a start that failed or containers that went).
    ToolsSession CurrentSession(bool background = false)
    {
        lock (sessionGate)
        {
            session ??= new(Env ?? throw new InvalidOperationException("Set up the world first."));
            var starting = session;
            if (starting.Ready is null or { IsFaulted: true } or { IsCanceled: true }) starting.Ready = Task.Run(() => StartSession(starting, background));
            return session;
        }
    }

    async Task<bool> StartSession(ToolsSession started, bool background)
    {
        var token = started.End.Token;
        // Opening the window never starts Docker Desktop; an action on a stopped engine reports it as it did before.
        if (background && await docker.Detect(token) != DockerState.Ready) throw new InvalidOperationException(DockerEngine.Describe(DockerState.Stopped));
        using var turn = await Exclusive(token);
        if ((await RefreshStatus(token)).Running) return true;
        started.Share ??= await SessionShare(token);
        lock (sessionGate) started.Held = true;
        if (await SessionUp(started, false, token)) return false;
        PlayerAssets.ReplaceClientFile(ToolsSettingsFile, Encoding.UTF8.GetBytes(ComposeStack.ToolsSettings));
        var stack = Stack;
        // A container of that name that is not up with the database (stopped, or its database stopped) goes first.
        await commands.Run(stack.RemoveTools(started.Env), token);
        var result = await commands.Run(stack.StartTools(started.Env, ToolsSettingsFile), token);
        // Another launcher process started the same container at the same moment: that one is taken over.
        if (result.ExitCode != 0 && !await SessionUp(started, false, token)) throw new IOException(result.Failure("Starting the world's database"));
        return false;
    }

    // Ends the session: removes its container and stops the database it started, unless the world's server runs or
    // another launcher action holds world.lock. Never throws (the window is closing); what failed goes to the folder's log.
    // Returns whether the session held a container.
    internal async Task<bool> EndSession()
    {
        var ended = await TakeSession();
        if (ended is not { Held: true }) return false;
        using var turn = await Exclusive(CancellationToken.None);
        ended.Share?.Dispose();
        try
        {
            using var alone = SessionAlone();
            if (alone == null)
            {
                Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} The session's containers keep running: another launcher uses them.");
                return true;
            }
            var stack = Stack;
            await commands.Run(stack.RemoveTools(ended.Env), CancellationToken.None);
            if ((await RefreshStatus(CancellationToken.None)).Running) return true;
            FileStream held;
            try { held = FolderLock(); }
            catch (IOException)
            {
                Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} The world's database keeps running: another launcher action is using this world.");
                return true;
            }
            using (held) await commands.Run(stack.StopDatabase(ended.Env), CancellationToken.None);
        }
        catch (Exception error) { Log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} Ending the launcher session failed: {error.Message}"); }
        return true;
    }

    // Takes the session away so no action uses it again, and waits for its start to finish or give up.
    async Task<ToolsSession?> TakeSession()
    {
        ToolsSession? ended;
        lock (sessionGate) { ended = session; session = null; }
        if (ended == null) return null;
        ended.End.Cancel();
        try { if (ended.Ready != null) await ended.Ready; }
        catch (Exception) { }
        return ended;
    }

    // Before a step that starts, stops, rebuilds or removes the world's containers; callers hold the world's queue. Ends
    // this session and removes the Tools container of any launcher session on this world, so Compose can take the world's
    // network down; the world's start leaves it to another launcher's session that uses it. The database this session
    // started is stopped too, unless the world runs or the step is the world's start (stopDatabase: false), whose server
    // needs it.
    async Task ReleaseSessionHeld(SharperEnv env, bool stopDatabase = true)
    {
        var ended = await TakeSession();
        ended?.Share?.Dispose();
        if (stopDatabase) await commands.Run(Stack.RemoveTools(env), CancellationToken.None);
        else
        {
            using var alone = SessionAlone();
            if (alone != null) await commands.Run(Stack.RemoveTools(env), CancellationToken.None);
        }
        if (stopDatabase && ended is { Held: true } && !(await RefreshStatus(CancellationToken.None)).Running)
            await commands.Run(Stack.StopDatabase(env), CancellationToken.None);
    }

    // Ends the session when a command line is done with the folder.
    internal IAsyncDisposable SessionScope() => new SessionCloser(this);

    sealed class SessionCloser(PlayerWorld world) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await world.EndSession();
    }

    // Runs a Tools command in the session and returns what it printed on its standard output (Docker's own messages go
    // to the error output). A command that failed because the session's containers went (Docker restarted, or another
    // launcher stopped the world) runs once more, in containers started again.
    async Task<string> WorldTool(Dictionary<string, string>? secrets, string what, CancellationToken token, params string[] arguments)
    {
        var current = CurrentSession();
        bool server = await current.Ready!.WaitAsync(token);
        var result = await commands.Run(Tool(server), token);
        if (result.ExitCode != 0 && !await SessionUp(current, server, token))
        {
            lock (sessionGate) if (session == current && current.Ready?.IsCompleted == true) current.Ready = null;
            current = CurrentSession();
            server = await current.Ready!.WaitAsync(token);
            result = await commands.Run(Tool(server), token);
        }
        if (result.ExitCode != 0) throw new IOException(result.Failure(what));
        return result.StandardOutput;

        Command Tool(bool server) => server ? Stack.ServerTool(current.Env, secrets, arguments) : Stack.SessionTool(current.Env, secrets, arguments);
    }

    async Task<bool> SessionUp(ToolsSession current, bool server, CancellationToken token)
    {
        var result = await commands.Run(Stack.RunningContainers(current.Env), token);
        return result.ExitCode == 0 && ComposeStack.SessionUp(result.StandardOutput, current.Env, server);
    }

    // One account as list-eve-accounts prints it: "<id> <login>" and then name=value fields. Sharper has added and dropped
    // fields (GM= went with 2026-12-16's staff roles), so only the id and the login are required and only disabled= is read.
    static readonly Regex AccountLine = new(@"^(\d+) (\S+)((?: [A-Za-z][A-Za-z0-9_]*=\S*)*)\z");

    // The accounts list-eve-accounts printed. Its standard output holds nothing but account lines, so any other line means a
    // Sharper whose format this launcher does not know: that is an error naming the Sharper version, never "no accounts".
    internal static WorldAccount[] ParseAccounts(string standardOutput, string sharper)
    {
        var accounts = new List<WorldAccount>();
        foreach (var line in standardOutput.Split('\n').Select(text => text.Trim()).Where(text => text.Length > 0))
        {
            var match = AccountLine.Match(line);
            bool disabled = false;
            bool understood = match.Success;
            if (understood)
                foreach (var field in match.Groups[3].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (field.StartsWith("disabled=", StringComparison.OrdinalIgnoreCase))
                        understood &= bool.TryParse(field["disabled=".Length..], out disabled);
            if (!understood)
                throw new InvalidDataException($"The launcher could not read this world's accounts: the Sharper this folder runs ({sharper}) printed \"{line}\", a format " +
                    "this launcher does not know. Nothing was changed and every saved file is kept; update the launcher, or use a Sharper version it knows.");
            accounts.Add(new WorldAccount(match.Groups[2].Value, disabled, null));
        }
        return accounts.ToArray();
    }

    // The Sharper this folder runs, as messages name it.
    string SharperName => (Building ?? Source).Describe;

    // The list this launcher last read in full, or that its own creation changed since: the window shows it and a creation
    // checks a login against it, so the world's accounts are read once per change. Null before a read, after one that
    // failed, and after a step that may change the world's accounts outside this launcher (setup, restore, removal).
    internal WorldAccount[]? Roster { get; private set; }

    // local-accounts.json is written only from a listing that was read in full.
    internal async Task<WorldAccount[]> ReadRoster(CancellationToken token)
    {
        Roster = null;
        var accounts = ParseAccounts(await WorldTool(null, "Listing the world's accounts", token, "list-eve-accounts", ComposeStack.StoreInContainer, OwnerEmail), SharperName);
        PlayerAssets.ReplaceClientFile(AccountRecord, JsonSerializer.SerializeToUtf8Bytes(accounts.Where(a => !a.IsDisabled).Select(a => a.Username).ToArray()));
        return Roster = accounts;
    }

    static bool Lists(IEnumerable<WorldAccount> accounts, string username) => accounts.Any(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase));

    // Creates the account. Once Sharper reports it created, `reported` gets the kept list with it (so a window shows it at
    // once), and the creation then confirms it with one more read of the world's list.
    internal async Task CreateAccount(string username, string password, CancellationToken token, Action<WorldAccount[]>? reported = null)
    {
        if (!Regex.IsMatch(username, @"^[A-Za-z0-9_-]{1,64}\z"))
            throw new InvalidDataException("Use 1–64 letters, numbers, underscores or hyphens for your login.");
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("Enter a password for this account.");
        if (!Configured) throw new InvalidOperationException("Finish world setup before creating accounts.");
        using var operation = Lock();
        var known = Roster ?? await ReadRoster(token);
        if (Lists(known, username)) throw new IOException(TakenLogin);
        // The password is saved before the account exists, so a world never holds an account whose password this PC lost.
        string path = PasswordPath(username);
        byte[]? earlier;
        try
        {
            byte[] secured = Protect(password);
            PrivateAccess.Folder(Path.GetDirectoryName(path)!);
            earlier = File.Exists(path) ? File.ReadAllBytes(path) : null;
            PrivateAccess.ReplaceFile(path, secured);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException("Windows could not save the account's password on this PC, so the account was not created.", ex);
        }
        void TakeBack()
        {
            if (earlier != null) PrivateAccess.ReplaceFile(path, earlier);
            else File.Delete(path);
        }
        try
        {
            await WorldTool(new() { ["EVESHARPER_EVE_PASSWORD"] = password }, "Creating the account", token,
                "create-eve-account", ComposeStack.StoreInContainer, OwnerEmail, username);
        }
        catch (IOException error) when (error.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            // The login was made since the kept list was read (another launcher, or the command line): that account keeps
            // the password saved for it before, and the kept list is read again when next shown.
            TakeBack();
            Roster = null;
            throw new IOException(TakenLogin, error);
        }
        catch
        {
            // Only the password this call saved is taken back, and only when Sharper reported the creation failed and the
            // world shows no such account: a creation that went through before failing keeps the password it logs in with.
            if (!await MayHaveAccount(username)) TakeBack();
            throw;
        }
        // Sharper reported the account created, so its password stays saved whatever the confirmation below finds.
        WorldAccount[] shown = [.. known, new WorldAccount(username, false, null)];
        Roster = shown;
        reported?.Invoke(shown);
        if (!Lists(await ReadRoster(token), username))
            throw new IOException("Sharper reported the account created, but its account list does not show it. Its password stays saved on this PC.");
    }

    const string TakenLogin = "That login already exists in this world.";

    // Whether the world may hold the account; true when its accounts cannot be read.
    async Task<bool> MayHaveAccount(string username)
    {
        try { return Lists(await ReadRoster(CancellationToken.None), username); }
        catch (Exception) { return true; }
    }

    // Imports one pilot snapshot (written by the character importer) through Sharper's import-transfer command.
    public async Task Import(string account, string snapshot, CancellationToken token)
    {
        using var operation = Lock();
        string folder = Path.Combine(WorldFolder, "imports");
        Directory.CreateDirectory(folder);
        string name = Guid.NewGuid().ToString("N") + ".json";
        File.Copy(snapshot, Path.Combine(folder, name));
        try
        {
            await WorldTool(null, "Importing the character", token, "import-transfer", ComposeStack.StoreInContainer, account,
                "/world/static.evescache", "/world/imports/" + name);
        }
        catch (IOException error) when (error.Message.Contains("(exit 2)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This Sharper version has no import-transfer command, so it cannot import characters yet.", error);
        }
        finally { File.Delete(Path.Combine(folder, name)); }
    }

    // ----- Connect -----

    // Opens an EVE client on another PC's world through its player listener; with clients already open from this
    // folder (by this launcher or another launcher process), opens another one on the same world.
    [SupportedOSPlatform("windows")]
    internal async Task<ClientSession> Join(WorldConnectionLink link, CancellationToken token, IReadOnlyList<string>? clientArguments = null)
    {
        if (!SupportsLocalPlay) throw new PlatformNotSupportedException(PlatformNotice);
        var route = ClientRoute.Listener(link);
        if (!ClientInstalled) throw new InvalidOperationException("Install EVE first.");
        return await OpenClient(route, clientArguments ?? [], holdFolder: true, token);
    }

    // ----- Folder and runtime -----

    public static void InspectFolder(string root)
    {
        if (SetupRemoval.PendingRemoval(root)) throw new IOException("Finish the interrupted removal in Settings first.");
        var marker = Path.Combine(root, SetupRemoval.MarkerFile);
        PlayerAssets.CheckClientPath(root, marker);
        if (!Directory.Exists(root)) return;
        if (File.Exists(marker))
        {
            string text = File.ReadAllText(marker);
            // An install from the earlier launcher is converted on its first start here; this only checks that it can be.
            if (text == OldInstall.Format && !OldInstall.Converted(root)) { OldInstall.Check(root); return; }
            if (!SetupRemoval.Claimed(root)) throw new IOException("This installation uses an unknown world format.");
            string client = Path.Combine(root, "client");
            if (Directory.Exists(client) && !PlayerAssets.MatchesBuild(client) && !PlayerAssets.CanRepairMissingBuild(root, client))
                throw new IOException("This installation has an incomplete or different EVE client. Choose another folder to keep these files.");
            return;
        }
        if (Directory.Exists(Path.Combine(root, "client")) && !PlayerAssets.MatchesBuild(Path.Combine(root, "client")))
            throw new IOException("The existing client is incomplete or from a different build. Its files have been kept.");
        var others = OtherFiles(root);
        if (others.Length != 0)
            throw new IOException($"This folder holds files the launcher does not use: {string.Join(", ", others.Take(5))}{(others.Length > 5 ? $" and {others.Length - 5} more" : "")}. " +
                "Choose an empty folder, a folder holding only the launcher and one Sharper source zip, or an existing EveSharper installation.");
        // A new install builds the one Sharper source zip the player put here; a second zip, or one that is not Sharper's
        // source, is named before anything is set up.
        var zips = SharperZip.In(root);
        if (zips.Length > 1) throw new IOException(SharperZip.TwoZips(zips));
        if (zips.Length == 1) SharperZip.Check(zips[0]);
    }

    // What a folder that is not an installation yet holds besides what a new install may start from: the launcher's own
    // program file, Sharper source zips, the EVE client and static data downloads with their folders, and a folder holding
    // an EVE client or client archive the player already had (at any depth; a wrong one is named when the client is
    // installed). A link is refused.
    static string[] OtherFiles(string root)
    {
        var others = new List<string>();
        HashSet<string>? holding = null;
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo && (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                (holding ??= ClientFinder.Scan(root).Paths.Select(path => ClientFinder.Relative(root, path).Split(Path.DirectorySeparatorChar)[0])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(entry.Name)) continue;
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"This folder contains a link ({entry.Name}). Choose an empty folder or an existing EveSharper installation.");
            if (entry is FileInfo && (entry.Name.Equals(PlayerAssets.Client.Name, StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Equals(PlayerAssets.Sde.Name, StringComparison.OrdinalIgnoreCase) || IsLauncher(root, entry.Name) ||
                entry.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))) continue;
            if (entry is DirectoryInfo && (entry.Name.Equals("downloads", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Equals("client", StringComparison.OrdinalIgnoreCase))) continue;
            others.Add(entry.Name);
        }
        return others.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static readonly System.Text.RegularExpressions.Regex LauncherName = new(@"^EveSharper\.Launcher( ?\(\d+\))?\.exe\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // The launcher's program file, as released or as a browser saves a second download of it, or this launcher's own.
    static bool IsLauncher(string root, string name) => LauncherName.IsMatch(name) ||
        (Environment.ProcessPath is { } self && Path.GetFileName(self).Equals(name, StringComparison.OrdinalIgnoreCase) &&
         Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(self))!).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase));

    // The folder the player keeps the launcher in (an updated launcher runs from its own copy and is told the original's).
    static string? LauncherFolder => Environment.GetEnvironmentVariable("EVESHARPER_LAUNCHER_FOLDER") ?? AppContext.BaseDirectory;

    // The launcher's folder when the player made it an install folder of its own: it holds a Sharper source zip and only
    // what a new install may start from, or an installation built from a zip there. Null otherwise.
    internal static string? ZipFolder()
    {
        try
        {
            if (LauncherFolder is not { } folder) return null;
            folder = Path.GetFullPath(folder);
            if (SharperZip.In(folder).Length == 0) return null;
            // An installation built from a zip there, also once it follows Sharper's main (an accepted update to main).
            if (SetupRemoval.Claimed(folder)) return SharperSource.Load(folder) is { Zip: not null } or { IsMain: true } ? folder : null;
            return OtherFiles(folder).Length == 0 ? folder : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    public static void Claim(string root)
    {
        InspectFolder(root);
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, SetupRemoval.MarkerFile);
        if (OldInstall.Adopt(root) || File.Exists(marker)) return;
        using var output = new StreamWriter(new FileStream(marker, FileMode.CreateNew));
        output.Write(SetupRemoval.Marker);
    }

    // The folder's lock for one launcher action; refused while Connect clients run from this folder in any launcher process.
    FileStream Lock()
    {
        var operation = FolderLock();
        try
        {
            if (SetupRemoval.OpenClients(root) != null) throw new IOException(SetupRemoval.ClientsOpenMessage);
            return operation;
        }
        catch { operation.Dispose(); throw; }
    }

    FileStream FolderLock()
    {
        try { return new(Path.Combine(root, "world.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("Another launcher action is using this world. Wait for it to finish, then try again.", error);
        }
    }

    // The bundled .NET runtime (pinned and SHA-512-checked when the launcher is built) runs Sharper's tools.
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

    // ----- Removal -----

    internal async Task<string> Remove(SetupRemoval.Parts parts, CancellationToken token)
    {
        if (parts.HasFlag(SetupRemoval.Parts.Database) && Env != null && Source.Current(root) == null)
            throw new InvalidOperationException("Removing the world's database needs Sharper's source. Fetch it again first (source fetch).");
        // The database volume is deleted only when it was made in this folder; a moved world keeps the one it had.
        if (parts.HasFlag(SetupRemoval.Parts.Database) && Own(make: false) is { Env: { } own, Record: { } record } && !IsHere(record.MadeIn))
            throw new InvalidOperationException($"This world was moved here from another folder, and its database is kept under the name it had there ({own.Project}). " +
                "The launcher deletes only a database it set up in this folder, so nothing was removed.");
        bool client = parts.HasFlag(SetupRemoval.Parts.Client) && SupportsLocalPlay && SetupRemoval.Claimed(root);
        if (client && (ClientsOpen || SetupRemoval.OpenClients(root) != null)) throw new InvalidOperationException("Close EVE before removing it.");
        // world.lock is held, and the selection validated, before anything is deleted, until the files are moved aside.
        using var removal = SetupRemoval.Begin(root, parts);
        if ((parts & (SetupRemoval.Parts.Server | SetupRemoval.Parts.Database)) != 0 && Env is { } env && Source.Current(root) != null)
        {
            await docker.Ensure(false, token);
            using var turn = await Exclusive(token);
            if ((await RefreshStatus(token)).Running) throw new InvalidOperationException("Stop the world before removing it.");
            await ReleaseSessionHeld(env);
            Roster = null;
            // The database lives in a Docker volume; only removing the world's data deletes it. Removing the server alone
            // removes the world's containers and keeps the volume.
            if (parts.HasFlag(SetupRemoval.Parts.Database))
                await commands.Checked(Stack.Down(env, removeData: true), "Removing the world's database volume", token);
            else await commands.Checked(Stack.Down(env), "Removing the world's containers", token);
            if (parts.HasFlag(SetupRemoval.Parts.Server)) await commands.Run(ComposeStack.RemoveImage(docker.Cli), token);
        }
        // start-client keeps its container's read permission on the client folder, and a record of it, until --revoke,
        // which needs Sharper's tools: a removal of the tools takes the grant back first, and a client removal after
        // them builds the tools again to take it back.
        bool recorded = SupportsLocalPlay && File.Exists(OldClientContainer.StartClientRecord(Client));
        if (client)
        {
            if (recorded && !CanRevoke && PlayerAssets.HasClient(Client)) await EnsureNativeTools(token);
            bool revoked = CanRevoke;
            if (revoked) progress.Report(await Tools.Revoke(Client, token));
            await ReleaseOldContainer(revoked, token);
        }
        else if (parts.HasFlag(SetupRemoval.Parts.Server) && recorded && CanRevoke) progress.Report(await Tools.Revoke(Client, token));
        string? kept = client && ClientFinder.Chosen(root) ? Client : null;
        string result = removal.Finish();
        return kept == null ? result : result + $" Your EVE client in {kept} was kept where it is; this installation no longer uses it.";
    }
}
