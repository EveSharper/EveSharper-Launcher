using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// The launcher's own update channel: stable launcher-vX.Y.Z releases of this repository, checked against GitHub's asset digest.
internal sealed class LauncherFeed(HttpClient http, string repository, long repositoryId)
{
    const long MaxPackage = 256L << 20;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly HttpClient PublicHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    });
    static readonly Regex LauncherTag = new(@"^launcher-v((?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){2})\z");
    internal sealed record LauncherAsset(Version Version, long Size, string Digest);
    internal const string LauncherFile = "EveSharper.Launcher.exe";
    record Channel(string Repository, long RepositoryId);

    public string ReleasePage => $"https://github.com/{repository}/releases";
    public bool Configured => repositoryId > 0;

    public static LauncherFeed Installed()
    {
        using var settings = Assembly.GetExecutingAssembly().GetManifestResourceStream("launcher-channel.json")!;
        var channel = JsonSerializer.Deserialize<Channel>(settings, Json)!;
        return new(PublicHttp, channel.Repository, channel.RepositoryId);
    }

    async Task<HttpResponseMessage> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("EveSharper-Launcher/0.1");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            using (response)
            {
                var location = response.Headers.Location ?? throw new InvalidDataException("Missing release redirect.");
                uri = new Uri(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    !(uri.Host is "github.com" or "api.github.com" || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Unrecognized release download location.");
            }
        }
        throw new InvalidDataException("Too many release redirects.");
    }

    static async Task<long> CopyLimited(HttpResponseMessage response, Stream output, long limit, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Release exceeds its size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long total = 0;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
            {
                total += count;
                if (total > limit) throw new InvalidDataException("Release exceeds its size limit.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return total;
    }

    static async Task<byte[]> Bytes(HttpResponseMessage response, long limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await CopyLimited(response, buffer, limit, token);
        return buffer.ToArray();
    }

    async Task<bool> CheckRepository(CancellationToken token)
    {
        using var info = await Get(new($"https://api.github.com/repos/{repository}"), token);
        if (info.StatusCode == HttpStatusCode.NotFound && repositoryId == 0) return false;
        using var doc = JsonDocument.Parse(await Bytes(info, 1024 * 1024, token));
        var repo = doc.RootElement;
        if (repo.GetProperty("private").GetBoolean() ||
            !string.Equals(repo.GetProperty("full_name").GetString(), repository, StringComparison.OrdinalIgnoreCase) ||
            (repositoryId > 0 && repo.GetProperty("id").GetInt64() != repositoryId))
            throw new InvalidDataException("The release repository identity has changed.");
        return true;
    }

    async Task<Version?> Latest(Regex tags, CancellationToken token)
    {
        if (!await CheckRepository(token)) return null;
        Version? newest = null;
        for (int page = 1; ; page++)
        {
            using var response = await Get(new($"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}"), token);
            using var document = JsonDocument.Parse(await Bytes(response, 16 * 1024 * 1024, token));
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
                var match = tags.Match(release.GetProperty("tag_name").GetString() ?? "");
                if (match.Success && Version.TryParse(match.Groups[1].Value, out var version) && (newest == null || version > newest))
                    newest = version;
            }
            if (document.RootElement.GetArrayLength() < 100) return newest;
        }
    }

    internal async Task<LauncherAsset?> NewLauncher(Version current, CancellationToken token)
    {
        if (repositoryId <= 0) throw new InvalidDataException("Missing launcher release repository ID.");
        var version = await Latest(LauncherTag, token);
        if (version == null || version <= current) return null;
        string tag = "launcher-v" + version;
        using var release = await Get(new($"https://api.github.com/repos/{repository}/releases/tags/{tag}"), token);
        using var doc = JsonDocument.Parse(await Bytes(release, 2 * 1024 * 1024, token));
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean() || root.GetProperty("tag_name").GetString() != tag)
            throw new InvalidDataException("The launcher release changed.");
        var asset = root.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == LauncherFile);
        var digest = asset.GetProperty("digest").GetString();
        long size = asset.GetProperty("size").GetInt64();
        if (asset.GetProperty("state").GetString() != "uploaded" || size is <= 0 or > MaxPackage ||
            asset.GetProperty("browser_download_url").GetString() != $"{ReleasePage}/download/{tag}/{LauncherFile}" ||
            digest == null || !Regex.IsMatch(digest, @"^sha256:[0-9a-f]{64}\z"))
            throw new InvalidDataException("GitHub did not provide a verified launcher asset.");
        return new(version, size, digest[7..]);
    }

    internal async Task DownloadLauncher(LauncherAsset asset, string destination, CancellationToken token)
    {
        using var response = await Get(new($"{ReleasePage}/download/launcher-v{asset.Version}/{LauncherFile}"),token);
        await WriteVerified(response,asset.Size,asset.Digest,destination,token);
    }

    static async Task WriteVerified(HttpResponseMessage package, long size, string sha256, string destination, CancellationToken token)
    {
        string path = Path.GetFullPath(destination);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".evesharper-{Guid.NewGuid():N}.partial");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            await using (file)
            {
                if (await CopyLimited(package, file, size, token) != size)
                    throw new InvalidDataException("The release download is incomplete.");
                file.Position = 0;
                var digest = await SHA256.HashDataAsync(file, token);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(sha256)))
                    throw new InvalidDataException("The downloaded release failed the integrity check.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}
