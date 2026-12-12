using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// Where the launcher gets Sharper's source: a GitHub repository at a branch, tag or commit (downloaded as a ZIP from
// codeload.github.com, anonymously), or a folder on this PC. The default repository is private today; players can
// fetch it once it is public, and until then a local folder works.
internal sealed record SharperSource(string? Folder, string Owner, string Repository, string Ref)
{
    internal static readonly SharperSource Default = new(null, "rrfarmer", "EveSharper", "main");
    internal const string SettingsFile = "sharper-source.json";
    internal const string FetchedFolder = "sharper-source";
    const long MaxArchive = 512L << 20;
    static readonly Regex Name = new(@"^[A-Za-z0-9_.-]{1,100}\z");
    static readonly Regex RefName = new(@"^[A-Za-z0-9_.\-/]{1,200}\z");
    static readonly string[] Required = ["compose.yaml", "compose.local.yaml", "compose.remote.yaml", "Dockerfile",
        Path.Combine("src", "EveSharper.Tools", "EveSharper.Tools.csproj")];

    internal string Describe => Folder ?? $"github.com/{Owner}/{Repository} at {Ref}";

    internal static SharperSource GitHub(string repository, string? reference)
    {
        var parts = repository.Split('/');
        var source = new SharperSource(null, parts[0], parts.Length == 2 ? parts[1] : "", reference ?? "main");
        source.Validate();
        return source;
    }

    internal static SharperSource Local(string folder) => new(Path.GetFullPath(folder), Default.Owner, Default.Repository, Default.Ref);

    internal void Validate()
    {
        if (Folder != null) return;
        if (!Name.IsMatch(Owner) || !Name.IsMatch(Repository) || Owner is "." or ".." || Repository is "." or "..")
            throw new InvalidDataException("Name the GitHub repository as owner/name.");
        if (!RefName.IsMatch(Ref) || Ref.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("Name a branch, tag or commit with letters, digits, dots, dashes, underscores and slashes.");
    }

    internal Uri Archive
    {
        get
        {
            Validate();
            string reference = string.Join('/', Ref.Split('/').Select(Uri.EscapeDataString));
            return new($"https://codeload.github.com/{Owner}/{Repository}/zip/{reference}");
        }
    }

    internal static SharperSource Load(string root)
    {
        string path = Path.Combine(root, SettingsFile);
        if (!File.Exists(path)) return Default;
        var saved = JsonSerializer.Deserialize<SharperSource>(File.ReadAllBytes(path)) ?? throw new InvalidDataException($"Unreadable {path}.");
        saved.Validate();
        return saved;
    }

    internal void Save(string root)
    {
        Validate();
        Directory.CreateDirectory(root);
        PlayerAssets.ReplaceClientFile(Path.Combine(root, SettingsFile), JsonSerializer.SerializeToUtf8Bytes(this));
    }

    internal static void CheckTree(string folder)
    {
        var missing = Required.Where(file => !File.Exists(Path.Combine(folder, file))).ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException($"{folder} is not a Sharper source tree with Docker Compose files (missing {string.Join(", ", missing)}).");
    }

    // The folder Compose builds from after the last fetch, or null before the first one.
    internal string? Current(string root)
    {
        string folder = Folder ?? Path.Combine(root, FetchedFolder);
        return Directory.Exists(folder) && Required.All(file => File.Exists(Path.Combine(folder, file))) ? folder : null;
    }

    internal async Task<string> Fetch(string root, HttpClient http, IProgress<string> progress, CancellationToken token)
    {
        if (Folder != null)
        {
            CheckTree(Folder);
            progress.Report($"Using Sharper's source in {Folder}.");
            return Folder;
        }
        string target = Path.Combine(root, FetchedFolder);
        string temp = target + "." + Guid.NewGuid().ToString("N");
        progress.Report($"Downloading Sharper's source from {Describe}…");
        try
        {
            Directory.CreateDirectory(temp);
            string zip = Path.Combine(temp, "source.zip");
            using (var request = new HttpRequestMessage(HttpMethod.Get, Archive))
            {
                request.Headers.UserAgent.ParseAdd("EveSharper-Launcher/0.1");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new IOException($"GitHub has no public {Owner}/{Repository} at {Ref}. Sharper's repository may still be private: " +
                        "choose a local source folder until it is public (EveSharper.Launcher source set --folder <path>).");
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxArchive) throw new InvalidDataException("Sharper's source archive is too large.");
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = File.Create(zip);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > MaxArchive) throw new InvalidDataException("Sharper's source archive is too large.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            string extracted = Path.Combine(temp, "x");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, extracted), token);
            // GitHub wraps the tree in one folder named after the repository and ref.
            var top = Directory.GetDirectories(extracted);
            if (top.Length != 1 || Directory.GetFiles(extracted).Length != 0) throw new InvalidDataException("Unexpected layout in Sharper's source archive.");
            CheckTree(top[0]);
            File.WriteAllText(Path.Combine(top[0], ".evesharper-source"), Describe);
            string? old = Directory.Exists(target) ? target + ".old-" + Guid.NewGuid().ToString("N") : null;
            if (old != null) Directory.Move(target, old);
            Directory.Move(top[0], target);
            if (old != null) Directory.Delete(old, true);
            progress.Report($"Fetched Sharper's source ({Describe}).");
            return target;
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }
}
