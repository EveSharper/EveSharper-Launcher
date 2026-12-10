using System.Net;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;

const string repository = "community/launcher";
const int repositoryId = 123;
var version = new Version(1, 2, 3);
var filename = ServerFeed.Filename(version);
var bytes = Archive();
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var files = new Dictionary<string, byte[]> {
    ["/repos/community/launcher"] = JsonSerializer.SerializeToUtf8Bytes(new { @private = false, full_name = repository, id = repositoryId }),
    ["/repos/community/launcher/releases"] = Encoding.UTF8.GetBytes("""[{"tag_name":"launcher-v9.9.9","draft":false,"prerelease":false},{"tag_name":"server-v2.0.0","draft":false,"prerelease":true},{"tag_name":"server-v1.2.3","draft":false,"prerelease":false}]""")
};
void Stage(Version selected, byte[] package)
{
    var name = ServerFeed.Filename(selected);
    var manifest = JsonSerializer.SerializeToUtf8Bytes(new {
        schema = 1, product = "EveSharper.Server", repository, repositoryId, version = selected.ToString(),
        platform = "win-x64", tag = $"server-v{selected}", filename = name, bytes = package.Length,
        sha256 = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant()
    });
    files["evesharper-release.json"] = manifest;
    files["evesharper-release.json.sig"] = signer.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    files[name] = package;
}
Stage(version, bytes);
using var client = new HttpClient(new Fixture(files));
var feed = new ServerFeed(client, repository, repositoryId, signer.ExportSubjectPublicKeyInfoPem());
if (await feed.Latest(default) != version) throw new Exception("Incorrect stable server release");
var directory = Directory.CreateTempSubdirectory("evesharper-feed-");
try
{
    var packageFolder = Directory.CreateDirectory(Path.Combine(directory.FullName, "host-package")).FullName;
    var host = new ProcessStartInfo { UseShellExecute = false, WorkingDirectory = directory.FullName };
    host.Environment["DOTNET_CONTENTROOT"] = directory.FullName;
    host.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
    host.Environment["DOTNET_EveSharper__StorePath"] = "wrong-world";
    host.Environment["EVESHARPER_EveSharper__PlayTicketPipe"] = "developer-pipe";
    host.Environment["EVESHARPER_STORE_SERVER"] = "existing-world";
    ServerInstallation.UseHostConfiguration(host, packageFolder);
    if (host.WorkingDirectory != directory.FullName || host.Environment["DOTNET_CONTENTROOT"] != packageFolder ||
        host.Environment["ASPNETCORE_CONTENTROOT"] != packageFolder || host.Environment["EVESHARPER_STORE_SERVER"] != "existing-world" ||
        host.Environment.ContainsKey("DOTNET_EveSharper__StorePath") || host.Environment.ContainsKey("EVESHARPER_EveSharper__PlayTicketPipe") ||
        host.Environment.ContainsKey("ASPNETCORE_ENVIRONMENT"))
        throw new Exception("Host setup lost the world or used configuration outside its installed server package.");
    LocalClientSettingsChecks.Run(directory.FullName);
    await WorldTransportChecks.Run(directory.FullName);
    await WorldAssetCatalogChecks.Run(directory.FullName);
    if (OperatingSystem.IsWindows()) SetupRemovalChecks.Run(directory.FullName);
    const string launcherTag = "launcher-v9.9.9";
    var launcherBytes = "unpublished-test-fixture"u8.ToArray();
    files["/repos/community/launcher/releases/tags/" + launcherTag] = JsonSerializer.SerializeToUtf8Bytes(new {
        draft = false, prerelease = false, tag_name = launcherTag,
        assets = new[] { new { name = ServerFeed.LauncherFile, state = "uploaded", size = launcherBytes.Length,
            browser_download_url = $"https://github.com/{repository}/releases/download/{launcherTag}/{ServerFeed.LauncherFile}",
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(launcherBytes)).ToLowerInvariant() } }
    });
    files[ServerFeed.LauncherFile] = launcherBytes;
    var launcher = await feed.NewLauncher(version, default) ?? throw new Exception("Launcher update missing");
    if (launcher.Version != new Version(9,9,9) || await feed.NewLauncher(launcher.Version,default) != null ||
        await feed.NewLauncher(new Version(10,0,0),default) != null) throw new Exception("Launcher version selection failed");
    string exe = Path.Combine(directory.FullName, ServerFeed.LauncherFile);
    await feed.DownloadLauncher(launcher,exe,default);
    if (!File.ReadAllBytes(exe).SequenceEqual(launcherBytes)) throw new Exception("Incorrect launcher download");
    File.Delete(exe);
    files[ServerFeed.LauncherFile] = new byte[launcherBytes.Length];
    try { await feed.DownloadLauncher(launcher,exe,default); throw new Exception("Accepted altered launcher"); }
    catch (InvalidDataException) { }
    if (File.Exists(exe)) throw new Exception("Retained rejected launcher");

    var output = Path.Combine(directory.FullName, filename);
    await feed.Download(version, output, default);
    if (!File.ReadAllBytes(output).SequenceEqual(bytes)) throw new Exception("Wrong downloaded bytes");
    try { await feed.Download(version, output, default); throw new Exception("Overwrote previous download"); }
    catch (IOException) { }
    File.Delete(output);
    files[filename] = new byte[bytes.Length];
    await MustReject();
    files[filename] = bytes;
    files["evesharper-release.json.sig"] = [0];
    await MustReject();
    async Task MustReject()
    {
        try { await feed.Download(version, output, default); throw new Exception("Accepted altered download"); }
        catch (InvalidDataException) { }
        if (directory.GetFiles().Length != 0) throw new Exception("Rejected download left files behind");
    }

    Stage(version, bytes);
    var root = Path.Combine(directory.FullName, "server");
    var installation = new ServerInstallation(root);
    if (installation.Read() != null) throw new Exception("Unexpected installation");
    await installation.Install(feed, version, default);
    var first = new ServerInstallation(root).Read()!;
    if (first.Version != version) throw new Exception("Installed version lost on restart");
    var newer = new Version(1, 3, 0);
    foreach (var bad in new[] { Archive("../escaped"), Archive("NUL.txt"), Archive("a:stream"), Archive(includeHost: false) })
    {
        Stage(newer, bad);
        try { await installation.Install(feed, newer, default); throw new Exception("Installed invalid package"); }
        catch (InvalidDataException) { }
        if (installation.Read() != first || Directory.GetDirectories(Path.Combine(root, "versions")).Length != 1)
            throw new Exception("Failed install disturbed previous version");
    }
    Stage(newer, Archive("new-runtime.dll"));
    var originalHost = Path.Combine(root, "versions", first.Folder.ToString("N"), "EveSharper.Host.exe");
    using var runningHost = File.OpenRead(originalHost);
    await installation.Install(feed, newer, default);
    var upgraded = new ServerInstallation(root).Read()!;
    if (upgraded.Version != newer || upgraded.Folder == first.Folder || !File.Exists(originalHost))
        throw new Exception("Side-by-side activation failed");
    await installation.Install(feed, version, default);
    await installation.Install(feed, newer, default);
    if (installation.Read() != upgraded) throw new Exception("Replaced same or newer installation");
    var local = Directory.CreateDirectory(Path.Combine(directory.FullName, "local"));
    var localZip = Path.Combine(local.FullName, ServerFeed.Filename(newer));
    File.WriteAllBytes(localZip,files[ServerFeed.Filename(newer)]);
    foreach (var side in new[]{"evesharper-release.json","evesharper-release.json.sig"})
        File.WriteAllBytes(Path.Combine(local.FullName,side),files[side]);
    var offlineInstall = new ServerInstallation(Path.Combine(directory.FullName,"offline"));
    using var offlineHttp = new HttpClient(new NoNetwork());
    var offlineFeed = new ServerFeed(offlineHttp, repository, repositoryId, signer.ExportSubjectPublicKeyInfoPem());
    var release = offlineFeed.OpenLocal(localZip);
    var looseWorld = Path.Combine(directory.FullName, "existing-world");
    var looseRuntime = Path.Combine(looseWorld,"server");
    ZipFile.ExtractToDirectory(localZip,looseRuntime);
    var looseInstallation = new ServerInstallation(looseRuntime);
    await looseInstallation.AdoptVerifiedZip(looseRuntime, release.Version, release.Copy, default);
    if (looseInstallation.Read() is not { } adopted || looseInstallation.Runtime(adopted.Folder) != looseRuntime ||
        Directory.Exists(Path.Combine(looseRuntime,"versions"))) throw new Exception("Existing server was duplicated.");

    await offlineInstall.Install(release.Version,release.Copy,default);
    if (offlineInstall.Read()?.Version != newer) throw new Exception("Offline install failed");
    File.Delete(Path.Combine(offlineInstall.Runtime(offlineInstall.Read()!.Folder), "EveSharper.Tools.dll"));
    if (offlineInstall.Read() != null) throw new Exception("Partial server marked ready");
    await offlineInstall.Install(release.Version,release.Copy,default);
    if (offlineInstall.Read()?.Version != newer) throw new Exception("Signed same-version repair failed");
    File.WriteAllBytes(localZip,[0]);
    try { await release.Copy(output,default); throw new Exception("Accepted altered local ZIP"); }
    catch (InvalidDataException) { }
    installation.RestoreAfterFailedSetup(first,upgraded);
    if (installation.Read() != first) throw new Exception("Failed to restore the previous runtime");
}
finally { directory.Delete(recursive: true); }
Console.WriteLine("Passed stable discovery, signed download, installation, upgrade and failed-update recovery checks.");

static byte[] Archive(string? extra = null, bool includeHost = true)
{
    using var stream = new MemoryStream();
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
    {
        var names = new List<string> { "EveSharper.Tools.dll", "appsettings.json", "EveSharper.Host.dll", "EveSharper.Host.deps.json", "EveSharper.Host.runtimeconfig.json", "runtimes/win/lib/mock.dll" };
        if (includeHost) names.Add("EveSharper.Host.exe");
        if (extra != null) names.Add(extra);
        foreach (var name in names)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write("fixture"u8);
        }
    }
    return stream.ToArray();
}

sealed class NoNetwork : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        throw new Exception("Offline install attempted a network request");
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
            "github.com" when (uri.AbsolutePath.StartsWith("/community/launcher/releases/download/server-v") || uri.AbsolutePath.StartsWith("/community/launcher/releases/download/launcher-v")) => uri.Segments[^1],
            _ => throw new Exception("Unexpected download destination")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[key]) });
    }
}
