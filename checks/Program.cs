using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;

// The child process HostingChecks starts as a stand-in client window.
if (args is [HostingChecks.WindowArgument])
{
    if (OperatingSystem.IsWindows()) HostingChecks.HoldWindow();
    return;
}
// The stand-ins HostingChecks.EndsWithLauncher starts: a launcher running a start-client, and a start-client running EVE.
if (args is [HostingChecks.LauncherArgument, var launcherPids])
{
    await HostingChecks.StandInLauncher(launcherPids);
    return;
}
if (args is [HostingChecks.StartClientArgument, var startClientPids])
{
    HostingChecks.StandInStartClient(startClientPids);
    return;
}
if (args is [HostingChecks.SleepArgument])
{
    Thread.Sleep(TimeSpan.FromMinutes(1));
    return;
}
// Measures the real client download from archive.org: live-download <empty folder> <connections per server> <seconds>
// [one-node|named-nodes], naming the megabytes each server sent; one-node refuses the item's metadata, so the download
// stays on the one server archive.org redirects to, and named-nodes leaves out the extra nodes of client-archive.json.
// The partial file is deleted.
if (args is ["live-download", var liveFolder, var liveConnections, var liveSeconds, ..] && (args.Length == 4 || args is [_, _, _, _, "one-node" or "named-nodes"]))
{
    var archive = PlayerAssets.Client;
    string? only = args.Length == 5 ? args[4] : null;
    string target = Path.Combine(Directory.CreateDirectory(liveFolder).FullName, archive.Name);
    var perServer = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
    var counting = new LiveCounter(perServer, refuseMetadata: only == "one-node") { InnerHandler = new HttpClientHandler() };
    var download = new ArchiveDownload(new HttpClient(counting) { Timeout = Timeout.InfiniteTimeSpan })
        { Connections = int.Parse(liveConnections), Chunks = archive.Chunks, ExtraNodes = only == null ? archive.ExtraNodes : [] };
    using var stopLive = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(liveSeconds)));
    var started = System.Diagnostics.Stopwatch.StartNew();
    DownloadProgress last = default;
    try
    {
        await download.Fetch(archive.Sources, target, archive.Bytes, archive.Sha256,
            done => { last = done; Console.WriteLine(Numbers.Text($"{started.Elapsed.TotalSeconds,5:F1} s  {done.Describe(archive.Name)}")); }, Console.WriteLine, stopLive.Token);
    }
    catch (OperationCanceledException) { }
    finally
    {
        File.Delete(ArchiveDownload.PartialPath(target));
        File.Delete(ArchiveDownload.StatePath(target));
    }
    Console.WriteLine(Numbers.Text($"{liveConnections} connections per server{(only == null ? "" : ", " + only)}: {last.Done / 1e6:F0} MB in {started.Elapsed.TotalSeconds:F0} s, {last.Done / started.Elapsed.TotalSeconds / 1e6:F1} MB/s on average, {last.BytesPerSecond / 1e6:F1} MB/s over the last 10 s; ") +
        string.Join(", ", perServer.OrderBy(server => server.Key).Select(server => Numbers.Text($"{server.Key} {server.Value / 1e6:F0} MB"))) + ".");
    return;
}
// Takes and restores a world copy with the launcher's own commands against a real PostgreSQL: live-world-copy <world
// folder> <source folder>. The world folder holds sharper.env (its Compose project, which a compose-project.json there
// decides over, and its database password) and
// player.store (its database on line 2), the source folder a compose.yaml naming the database image, and a container of
// that image answers as db on the project's network. The copy stays in the world folder's before-update.
if (args is ["live-world-copy", var liveWorld, var liveSource])
{
    var env = SharperEnv.Read(liveWorld) ?? throw new Exception("No sharper.env in " + liveWorld);
    if (WorldProject.Read(liveWorld) is { } recorded) env = env with { Project = recorded.Project };
    var copy = new WorldCopy(SystemCommands.Instance, "docker", new ComposeStack("docker", liveSource, liveWorld), env, new HostingChecks.SyncProgress([]));
    string old = WorldCopy.Database(liveWorld) ?? throw new Exception("No player.store in " + liveWorld);
    var taken = await copy.Take(old, SharperSource.Main, null, "a throwaway live proof", default);
    Console.WriteLine($"Copied {old} into {WorldCopy.In(liveWorld)}: {new FileInfo(Path.Combine(WorldCopy.In(liveWorld), WorldCopy.DumpFile)).Length} bytes, SHA-256 {taken.Sha256}.");
    string fresh = await copy.Put(taken, default);
    Console.WriteLine($"Restored the copy into {fresh}; player.store now names {File.ReadAllLines(Path.Combine(liveWorld, "player.store"))[1]}.");
    return;
}
// Runs only the hosting checks: hosting; only the update's world copy and restore checks: world-copy.
if (args is ["hosting" or "world-copy"])
{
    var only = Directory.CreateTempSubdirectory("evesharper-hosting-checks-");
    try
    {
        if (args[0] == "hosting") await HostingChecks.Run(only.FullName);
        else if (OperatingSystem.IsWindows()) await HostingChecks.UpdateCopiesWorld(only.FullName);
    }
    finally { only.Delete(recursive: true); }
    Console.WriteLine(args[0] == "hosting" ? "Passed hosting checks." : "Passed world copy and restore checks.");
    return;
}
// Runs only the install step checks: install-run.
if (args is ["install-run"])
{
    await InstallRunChecks.Run();
    Console.WriteLine("Passed install step checks.");
    return;
}
// Runs only the number formatting checks: numbers.
if (args is ["numbers"])
{
    NumberFormatChecks.Run();
    Console.WriteLine("Passed number formatting checks.");
    return;
}
// Runs only the character importer's checks on a save from another server: server-save.
if (args is ["server-save"])
{
    var only = Directory.CreateTempSubdirectory("evesharper-server-save-checks-");
    try { await ServerSaveChecks.Run(only.FullName); }
    finally { only.Delete(recursive: true); }
    Console.WriteLine("Passed server save import checks.");
    return;
}
// Runs only the hosting checks (Docker, source, Compose, tools, start-client, world commands, the world's Compose
// project): hosting; or only the world's Compose project: hosting world-project.
if (args is ["hosting"] or ["hosting", "world-project"])
{
    var only = Directory.CreateTempSubdirectory("evesharper-hosting-checks-");
    try
    {
        if (args.Length == 1) await HostingChecks.Run(only.FullName);
        else if (OperatingSystem.IsWindows()) await HostingChecks.WorldProjects(only.FullName);
        else throw new PlatformNotSupportedException("The world's Compose project checks run on Windows.");
    }
    finally { only.Delete(recursive: true); }
    Console.WriteLine("Passed hosting checks.");
    return;
}
// Runs only the archive download checks: archive-download.
if (args is ["archive-download"])
{
    var only = Directory.CreateTempSubdirectory("evesharper-download-checks-");
    try { await ArchiveDownloadChecks.Run(only.FullName); }
    finally { only.Delete(recursive: true); }
    Console.WriteLine("Passed archive download checks.");
    return;
}
const string repository = "community/launcher";
const int repositoryId = 123;
var version = new Version(1, 2, 3);
var files = new Dictionary<string, byte[]> {
    ["/repos/community/launcher"] = JsonSerializer.SerializeToUtf8Bytes(new { @private = false, full_name = repository, id = repositoryId }),
    ["/repos/community/launcher/releases"] = Encoding.UTF8.GetBytes("""[{"tag_name":"launcher-v9.9.9","draft":false,"prerelease":false},{"tag_name":"launcher-v10.0.0","draft":false,"prerelease":true}]""")
};
using var client = new HttpClient(new Fixture(files));
var feed = new LauncherFeed(client, repository, repositoryId);
var directory = Directory.CreateTempSubdirectory("evesharper-checks-");
bool passed = false;
try
{
    await ArchiveDownloadChecks.Run(directory.FullName);
    await WorldAssetCatalogChecks.Run(directory.FullName);
    await HostingChecks.Run(directory.FullName);
    await InstallRunChecks.Run();
    NumberFormatChecks.Run();
    if (OperatingSystem.IsWindows()) SetupRemovalChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) OldInstallChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) await ServerSaveChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) await OldWorldMoveChecks.Run(directory.FullName);
    const string launcherTag = "launcher-v9.9.9";
    var launcherBytes = "unpublished-test-fixture"u8.ToArray();
    files["/repos/community/launcher/releases/tags/" + launcherTag] = JsonSerializer.SerializeToUtf8Bytes(new {
        draft = false, prerelease = false, tag_name = launcherTag,
        assets = new[] { new { name = LauncherFeed.LauncherFile, state = "uploaded", size = launcherBytes.Length,
            browser_download_url = $"https://github.com/{repository}/releases/download/{launcherTag}/{LauncherFeed.LauncherFile}",
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(launcherBytes)).ToLowerInvariant() } }
    });
    files[LauncherFeed.LauncherFile] = launcherBytes;
    var launcher = await feed.NewLauncher(version, default) ?? throw new Exception("Launcher update missing");
    if (launcher.Version != new Version(9,9,9) || await feed.NewLauncher(launcher.Version,default) != null ||
        await feed.NewLauncher(new Version(10,0,0),default) != null) throw new Exception("Launcher version selection failed");
    string exe = Path.Combine(directory.FullName, LauncherFeed.LauncherFile);
    await feed.DownloadLauncher(launcher,exe,default);
    if (!File.ReadAllBytes(exe).SequenceEqual(launcherBytes)) throw new Exception("Incorrect launcher download");
    File.Delete(exe);
    files[LauncherFeed.LauncherFile] = new byte[launcherBytes.Length];
    try { await feed.DownloadLauncher(launcher,exe,default); throw new Exception("Accepted altered launcher"); }
    catch (InvalidDataException) { }
    if (File.Exists(exe)) throw new Exception("Retained rejected launcher");
    passed = true;
}
finally
{
    // A failed check can leave a client set holding its folder; the check's own failure is the one to report.
    try { directory.Delete(recursive: true); }
    catch (IOException) when (!passed) { }
}
Console.WriteLine("Passed launcher update, archive download, asset catalog, hosting, start-client, old-install conversion, server save import, old-world move and removal checks.");

// Counts the bytes each server sends in parts for live-download; with refuseMetadata, the item's metadata is answered 404.
sealed class LiveCounter(System.Collections.Concurrent.ConcurrentDictionary<string, long> perServer, bool refuseMetadata) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (refuseMetadata && request.RequestUri!.AbsolutePath.StartsWith("/metadata/"))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        var response = await base.SendAsync(request, token);
        if (response.StatusCode != HttpStatusCode.PartialContent) return response;
        string host = response.RequestMessage!.RequestUri!.Host;
        var counted = new StreamContent(new Counted(await response.Content.ReadAsStreamAsync(token), count => perServer.AddOrUpdate(host, count, (_, total) => total + count)));
        foreach (var header in response.Content.Headers) counted.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = counted;
        return response;
    }

    sealed class Counted(Stream inner, Action<long> add) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int count = await inner.ReadAsync(buffer, token);
            add(count);
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) { int read = inner.Read(buffer, offset, count); add(read); return read; }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

sealed class Fixture(Dictionary<string, byte[]> files) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (request.Headers.Authorization != null || uri.Scheme != "https")
            throw new Exception("Unexpected credentials or transport");
        var key = uri.Host switch {
            "api.github.com" => uri.AbsolutePath,
            "github.com" when (uri.AbsolutePath.StartsWith("/community/launcher/releases/download/launcher-v")) => uri.Segments[^1],
            _ => throw new Exception("Unexpected download destination")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[key]) });
    }
}
