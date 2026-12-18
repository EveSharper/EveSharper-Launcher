using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// One commit of Sharper's main: its ID, its git tree ID and when it was committed (null for an install from before the
// launcher recorded it).
internal sealed record SharperCommit(string Commit, string Tree, DateTimeOffset? Date)
{
    // The Sharper commit an install folder runs: its tools, and a hosted world's image, are built from it.
    internal const string File = "sharper-commit.json";

    internal string Short => Commit[..12];
    internal string Describe => Short + (Date is { } date ? " from " + date.ToUniversalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "");

    internal static SharperCommit? Load(string root)
    {
        string path = Path.Combine(root, File);
        if (!System.IO.File.Exists(path)) return null;
        var saved = JsonSerializer.Deserialize<SharperCommit>(System.IO.File.ReadAllBytes(path));
        if (saved?.Commit is null || saved.Tree is null) throw new InvalidDataException($"Unreadable {path}.");
        SharperSource.Main.At(saved);
        return saved;
    }

    internal void Save(string root) => PlayerAssets.ReplaceClientFile(Path.Combine(root, File), JsonSerializer.SerializeToUtf8Bytes(this));
}

// Another Sharper than the one an install folder runs, offered to the player; nothing changes until they accept: a newer
// commit of Sharper's main (Newest) for a folder that runs main, or another source zip the player put in a folder built
// from one (Zip). A folder built from a source zip is also offered main's newer commit (FromZip), and follows main once
// the player accepts it. Installed says what the folder runs.
internal sealed record SharperUpdate(string Installed, SharperCommit? Newest, SharperZip? Zip, bool FromZip = false)
{
    internal static SharperUpdate OfMain(SharperCommit installed, SharperCommit newest) => new("Sharper's main at commit " + installed.Describe, newest, null);
    internal static SharperUpdate OfZipToMain(SharperSource installed, SharperCommit newest) => new(installed.Describe, newest, null, FromZip: true);

    internal string Offered => Newest is { } newest ? "Sharper's main at commit " + newest.Describe : SharperSource.FromZip(Zip!).Describe;
}

// Where the launcher gets Sharper's source. By default it is Sharper's main (rrfarmer/EveSharper), the production release:
// the launcher resolves main's newest commit with GitHub's API, downloads that commit's archive from codeload.github.com
// (anonymously) and builds only when the archive's files make exactly that commit's git tree, so a changed download never
// changes what it builds and runs. An install keeps the commit it was built from (SharperCommit) until the player accepts
// an update to main's newest one. A player may choose another GitHub repository at a branch, tag or commit, or a folder
// on this PC; that is their own code, not checked against a commit, and is always named so. A Sharper source zip in the
// install folder (SharperZip) is the player's own copy, built from exactly the zip installed (its SHA-256), with the commit
// GitHub wrote in it as Ref when it names one. The default repository is private today; players can fetch it once it is
// public, and until then a source zip or a local folder works.
internal sealed record SharperSource(string? Folder, string Owner, string Repository, string Ref, string? Tree = null,
    string? Zip = null, string? ZipSha256 = null, DateTimeOffset? ZipMade = null)
{
    internal static readonly SharperSource Main = new(null, "rrfarmer", "EveSharper", "main");
    internal const string SettingsFile = "sharper-source.json";
    internal const string FetchedFolder = "sharper-source";
    // Written into a fetched tree and into the tools built from it: the source they came from (Identity).
    internal const string IdentityFile = ".evesharper-source";
    const long MaxArchive = 512L << 20;
    static readonly Regex Name = new(@"^[A-Za-z0-9_.-]{1,100}\z");
    static readonly Regex RefName = new(@"^[A-Za-z0-9_.\-/]{1,200}\z");
    static readonly Regex ObjectId = new(@"^[0-9a-f]{40}\z");
    // What a tree must hold to be Sharper's source, as paths in a zip.
    internal static readonly string[] RequiredFiles = ["compose.yaml", "compose.local.yaml", "compose.remote.yaml", "Dockerfile",
        "src/EveSharper.Tools/EveSharper.Tools.csproj"];
    static readonly string[] Required = RequiredFiles.Select(file => file.Replace('/', Path.DirectorySeparatorChar)).ToArray();
    static readonly Regex Sha256 = new(@"^[0-9a-f]{64}\z");

    internal bool IsMain => this == Main;
    // One commit of Sharper's main, checked against its tree after download.
    bool MainCommit => Tree != null && Folder == null && Zip == null && Owner == Main.Owner && Repository == Main.Repository;

    // The commit a source zip was made from, when GitHub wrote it in the zip.
    internal string? ZipCommit => Zip != null && ObjectId.IsMatch(Ref) ? Ref : null;

    internal string Describe => IsMain ? $"Sharper's main (github.com/{Owner}/{Repository}), each commit checked after download"
        : Zip != null ? $"Sharper from your source zip {Path.GetFileName(Zip)} (" + (ZipCommit is { } commit ? $"commit {commit[..12]} from " : "made ") +
            ZipMade.GetValueOrDefault().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ")"
        : MainCommit ? $"Sharper's main at commit {Ref[..12]} (github.com/{Owner}/{Repository})"
        : (Folder ?? $"github.com/{Owner}/{Repository} at {Ref}") + " (your choice, not Sharper's main)";

    // What a fetched tree and the tools built from it must name to count as this source's.
    internal string Identity => Folder != null ? "folder " + Folder
        : Zip != null ? $"zip sha256 {ZipSha256}" + (ZipCommit is { } commit ? " commit " + commit : "")
        : Tree != null ? $"github.com/{Owner}/{Repository} commit {Ref} tree {Tree}" : $"github.com/{Owner}/{Repository} at {Ref}";

    // Main's commit as a source that builds only from an archive of exactly that commit's tree.
    internal SharperSource At(SharperCommit commit)
    {
        if (!IsMain) throw new InvalidOperationException("Only Sharper's main is installed by commit.");
        var source = this with { Ref = commit.Commit, Tree = commit.Tree };
        source.Validate();
        return source;
    }

    static readonly Regex MainIdentity = new($@"^github\.com/{Main.Owner}/{Main.Repository} commit ([0-9a-f]{{40}}) tree ([0-9a-f]{{40}})\z");

    // The commit of Sharper's main a fetched tree or built tools name (an install from before the launcher recorded its
    // commit names it only there), or null when they name another source.
    internal static SharperCommit? MainCommitIn(string? identity) =>
        identity != null && MainIdentity.Match(identity) is { Success: true } match ? new(match.Groups[1].Value, match.Groups[2].Value, null) : null;

    // Main's newest commit, its tree and its date, from GitHub's API (anonymously).
    internal async Task<SharperCommit> Newest(HttpClient http, CancellationToken token)
    {
        if (!IsMain) throw new InvalidOperationException("Only Sharper's main is followed to its newest commit.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Owner}/{Repository}/commits/{Ref}");
        request.Headers.UserAgent.ParseAdd("EveSharper-Launcher/0.1");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            throw new IOException($"GitHub has no public {Owner}/{Repository} main. Sharper's repository may still be private: " +
                "choose a local source folder until it is public (EveSharper.Launcher source set --folder <path> --unreviewed).");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        try
        {
            var root = json.RootElement;
            var commit = root.GetProperty("commit");
            var newest = new SharperCommit(root.GetProperty("sha").GetString()!, commit.GetProperty("tree").GetProperty("sha").GetString()!,
                commit.GetProperty("committer").GetProperty("date").GetDateTimeOffset());
            At(newest);
            return newest;
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException or NullReferenceException)
        {
            throw new InvalidDataException($"GitHub's answer for {Owner}/{Repository} main names no commit and tree.");
        }
    }

    internal static SharperSource GitHub(string repository, string? reference)
    {
        var parts = repository.Split('/');
        var source = new SharperSource(null, parts[0], parts.Length == 2 ? parts[1] : "", reference ?? "main");
        source.Validate();
        return source;
    }

    internal static SharperSource Local(string folder) => new(Path.GetFullPath(folder), Main.Owner, Main.Repository, Main.Ref);

    // The player's source zip, at the commit GitHub wrote in it when it names one.
    internal static SharperSource FromZip(SharperZip zip) => new(null, Main.Owner, Main.Repository, zip.Commit ?? "", null, zip.File, zip.Sha256, zip.Made);

    internal void Validate()
    {
        if (Folder != null) return;
        if (Zip != null)
        {
            if (!Path.IsPathFullyQualified(Zip) || ZipSha256 is null || !Sha256.IsMatch(ZipSha256) || ZipMade is null || Tree != null || (Ref.Length != 0 && !ObjectId.IsMatch(Ref)))
                throw new InvalidDataException("A source zip is named by its full path, its SHA-256 and, when it names one, its commit.");
            return;
        }
        if (!Name.IsMatch(Owner) || !Name.IsMatch(Repository) || Owner is "." or ".." || Repository is "." or "..")
            throw new InvalidDataException("Name the GitHub repository as owner/name.");
        if (!RefName.IsMatch(Ref) || Ref.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("Name a branch, tag or commit with letters, digits, dots, dashes, underscores and slashes.");
        if (Tree != null && (!ObjectId.IsMatch(Tree) || !ObjectId.IsMatch(Ref)))
            throw new InvalidDataException("A checked source names a full commit ID and its full tree ID.");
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
        if (!File.Exists(path)) return Main;
        var saved = JsonSerializer.Deserialize<SharperSource>(File.ReadAllBytes(path)) ?? throw new InvalidDataException($"Unreadable {path}.");
        saved.Validate();
        return saved;
    }

    internal void Save(string root)
    {
        Validate();
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, SettingsFile);
        if (IsMain) File.Delete(path);
        else PlayerAssets.ReplaceClientFile(path, JsonSerializer.SerializeToUtf8Bytes(this));
    }

    internal static void CheckTree(string folder)
    {
        var missing = Required.Where(file => !File.Exists(Path.Combine(folder, file))).ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException($"{folder} is not a Sharper source tree with Docker Compose files (missing {string.Join(", ", missing)}).");
    }

    // The folder the last fetch left, whatever source it came from, or null before the first one. Compose runs a
    // world already set up from it; building needs Fetched.
    internal string? Current(string root)
    {
        string folder = Folder ?? Path.Combine(root, FetchedFolder);
        return Directory.Exists(folder) && Required.All(file => File.Exists(Path.Combine(folder, file))) ? folder : null;
    }

    // The tree this source builds from: a local folder as it is, a downloaded one only when it came from this source.
    internal string? Fetched(string root) =>
        Current(root) is { } folder && (Folder != null || BuiltFrom(folder) == Identity) ? folder : null;

    // The source identity written into a folder, or null when it names none.
    internal static string? BuiltFrom(string folder)
    {
        string path = Path.Combine(folder, IdentityFile);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    internal async Task<string> Fetch(string root, HttpClient http, IProgress<string> progress, CancellationToken token)
    {
        if (Folder != null)
        {
            CheckTree(Folder);
            progress.Report($"Using Sharper's source in {Describe}.");
            return Folder;
        }
        // Main moves, so it is fetched only as one of its commits, checked against that commit's tree.
        if (IsMain) throw new InvalidOperationException("Sharper's main is fetched by commit, never as a moving branch.");
        string target = Path.Combine(root, FetchedFolder);
        string temp = target + "." + Guid.NewGuid().ToString("N");
        progress.Report(Zip != null ? $"Unpacking {Describe}…" : $"Downloading {Describe}…");
        try
        {
            Directory.CreateDirectory(temp);
            if (Zip != null)
            {
                var installed = await Task.Run(InstalledZip, token);
                return await Unpack(installed.File, temp, target, progress, token);
            }
            string zip = Path.Combine(temp, "source.zip");
            using (var request = new HttpRequestMessage(HttpMethod.Get, Archive))
            {
                request.Headers.UserAgent.ParseAdd("EveSharper-Launcher/0.1");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new IOException($"GitHub has no public {Owner}/{Repository} at {Ref}. Sharper's repository may still be private: " +
                        "choose a local source folder until it is public (EveSharper.Launcher source set --folder <path> --unreviewed).");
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
            if (Tree != null)
            {
                string tree = await Task.Run(() => TreeOf(zip), token);
                if (tree != Tree)
                    throw new InvalidDataException($"The downloaded archive is not Sharper's commit {Ref}: its files make git tree {tree}, not {Tree}. Nothing was built from it.");
            }
            await Task.Run(() => SharperZip.Check(zip, "Sharper's downloaded source archive"), token);
            return await Unpack(zip, temp, target, progress, token);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    // The installed source zip, checked to be the same file it was when it was installed.
    SharperZip InstalledZip()
    {
        if (!File.Exists(Zip))
            throw new FileNotFoundException($"The source zip this installation was built from is gone ({Zip}). Put it back, or put the Sharper zip you want in the folder and accept it as an update.");
        var zip = SharperZip.Read(Zip);
        if (zip.Sha256 != ZipSha256)
            throw new InvalidDataException($"{zip.Name} has changed since this installation was built from it. Accept it as an update (Update Sharper in Settings, or source update --apply) to build from it.");
        return zip;
    }

    // Unpacks a checked source zip's top folder (GitHub wraps the tree in one folder named after the repository and ref)
    // into temp, then puts it in place of target, naming this source.
    async Task<string> Unpack(string zip, string temp, string target, IProgress<string> progress, CancellationToken token)
    {
        string extracted = Path.Combine(temp, "x");
        await Task.Run(() => SharperZip.Extract(zip, extracted, Zip != null ? null : "Sharper's downloaded source archive"), token);
        CheckTree(extracted);
        File.WriteAllText(Path.Combine(extracted, IdentityFile), Identity);
        string? old = Directory.Exists(target) ? target + ".old-" + Guid.NewGuid().ToString("N") : null;
        if (old != null) Directory.Move(target, old);
        Directory.Move(extracted, target);
        if (old != null) Directory.Delete(old, true);
        progress.Report(Zip != null ? $"Unpacked {Describe}." : $"Fetched {Describe}.");
        return target;
    }

    // Git's tree ID of an archive git archive (and so GitHub) made of one commit, from the archive's files under its one
    // top folder: each file's blob ID from its bytes and its mode (executable or symbolic link from the Unix mode the
    // archive records), folders as git orders them. It equals the commit's tree ID only when the archive holds exactly
    // that commit's files.
    internal static string TreeOf(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        string? top = null;
        var root = new GitFolder();
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName;
            int slash = name.IndexOf('/');
            if (slash <= 0 || (top ??= name[..slash]) != name[..slash]) throw new InvalidDataException("Unexpected layout in Sharper's source archive.");
            string rest = name[(slash + 1)..];
            if (rest.Length == 0 || rest.EndsWith('/')) continue; // git records no folder of its own
            var parts = rest.Split('/');
            if (parts.Any(part => part is "" or "." or ".." || part.Contains('\\') || part.Contains('\0')))
                throw new InvalidDataException($"Unexpected path {name} in Sharper's source archive.");
            var folder = root;
            foreach (var part in parts[..^1]) folder = folder.Folder(part);
            uint unix = (uint)entry.ExternalAttributes >> 16;
            string mode = (unix & 0xF000) == 0xA000 ? "120000" : (unix & 0x49) != 0 ? "100755" : "100644";
            using var content = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(content);
            folder.File(parts[^1], mode, ObjectHash("blob", content.ToArray()));
        }
        if (top == null) throw new InvalidDataException("Sharper's source archive is empty.");
        return Convert.ToHexString(root.Id()).ToLowerInvariant();
    }

    static byte[] ObjectHash(string kind, byte[] content)
    {
        byte[] header = Encoding.ASCII.GetBytes($"{kind} {content.Length}\0");
        return SHA1.HashData([.. header, .. content]);
    }

    sealed class GitFolder
    {
        readonly Dictionary<string, GitFolder> folders = new(StringComparer.Ordinal);
        readonly Dictionary<string, (string Mode, byte[] Id)> files = new(StringComparer.Ordinal);

        internal GitFolder Folder(string name)
        {
            if (files.ContainsKey(name)) throw new InvalidDataException($"Sharper's source archive holds {name} as a file and a folder.");
            if (!folders.TryGetValue(name, out var folder)) folders[name] = folder = new();
            return folder;
        }

        internal void File(string name, string mode, byte[] id)
        {
            if (folders.ContainsKey(name) || !files.TryAdd(name, (mode, id)))
                throw new InvalidDataException($"Sharper's source archive holds {name} twice.");
        }

        // Git sorts a tree's entries by name bytes, a folder's name as if it ended in a slash.
        internal byte[] Id()
        {
            var entries = files.Select(file => (Key: Encoding.UTF8.GetBytes(file.Key), Name: file.Key, file.Value.Mode, file.Value.Id))
                .Concat(folders.Select(folder => (Key: Encoding.UTF8.GetBytes(folder.Key + "/"), Name: folder.Key, Mode: "40000", Id: folder.Value.Id())))
                .OrderBy(entry => entry.Key, Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b)));
            using var tree = new MemoryStream();
            foreach (var entry in entries)
            {
                tree.Write(Encoding.ASCII.GetBytes(entry.Mode + " "));
                tree.Write(Encoding.UTF8.GetBytes(entry.Name));
                tree.WriteByte(0);
                tree.Write(entry.Id);
            }
            return ObjectHash("tree", tree.ToArray());
        }
    }
}
