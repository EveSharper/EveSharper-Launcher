using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;

const string repository = "community/launcher";
const int repositoryId = 123;
var version = new Version(1, 2, 3);
var filename = ServerFeed.Filename(version);
var bytes = Encoding.UTF8.GetBytes("server build fixture");
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var manifest = JsonSerializer.SerializeToUtf8Bytes(new {
    schema = 1, product = "EveSharper.Server", repository, repositoryId, version = version.ToString(),
    platform = "win-x64", tag = "server-v1.2.3", filename, bytes = bytes.Length,
    sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
});
var signature = signer.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
var files = new Dictionary<string, byte[]> {
    ["/repos/community/launcher"] = JsonSerializer.SerializeToUtf8Bytes(new { @private = false, full_name = repository, id = repositoryId }),
    ["/repos/community/launcher/releases"] = Encoding.UTF8.GetBytes("""[{"tag_name":"launcher-v9.9.9","draft":false,"prerelease":false},{"tag_name":"server-v2.0.0","draft":false,"prerelease":true},{"tag_name":"server-v1.2.3","draft":false,"prerelease":false}]"""),
    ["evesharper-release.json"] = manifest,
    ["evesharper-release.json.sig"] = signature,
    [filename] = bytes
};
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
}
finally { directory.Delete(recursive: true); }
Console.WriteLine("Passed stable release discovery, signature, hash, and no-overwrite checks.");

sealed class Fixture(Dictionary<string, byte[]> files) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (request.Headers.Authorization != null || uri.Scheme != "https")
            throw new Exception("Unexpected credentials or transport");
        var key = uri.Host switch {
            "api.github.com" => uri.AbsolutePath,
            "github.com" when uri.AbsolutePath.StartsWith("/community/launcher/releases/download/server-v1.2.3/") => uri.Segments[^1],
            _ => throw new Exception("Unexpected download destination")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[key]) });
    }
}
