using System.Net;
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
}
finally { directory.Delete(recursive: true); }
Console.WriteLine("Passed stable discovery, signed download, installation, upgrade and failed-update recovery checks.");

static byte[] Archive(string? extra = null, bool includeHost = true)
{
    using var stream = new MemoryStream();
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
    {
        var names = new List<string> { "EveSharper.Host.dll", "EveSharper.Host.deps.json", "EveSharper.Host.runtimeconfig.json", "runtimes/win/lib/mock.dll" };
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

sealed class Fixture(Dictionary<string, byte[]> files) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (request.Headers.Authorization != null || uri.Scheme != "https")
            throw new Exception("Unexpected credentials or transport");
        var key = uri.Host switch {
            "api.github.com" => uri.AbsolutePath,
            "github.com" when uri.AbsolutePath.StartsWith("/community/launcher/releases/download/server-v") => uri.Segments[^1],
            _ => throw new Exception("Unexpected download destination")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[key]) });
    }
}
