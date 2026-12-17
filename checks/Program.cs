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
    await WorldAssetCatalogChecks.Run(directory.FullName);
    await HostingChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) SetupRemovalChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) OldInstallChecks.Run(directory.FullName);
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
Console.WriteLine("Passed launcher update, asset catalog, hosting, start-client, old-install conversion, old-world move and removal checks.");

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
