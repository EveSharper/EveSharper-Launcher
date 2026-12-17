using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// Where the launcher gets Sharper's source. By default it is one reviewed commit of rrfarmer/EveSharper: the launcher
// downloads that commit's archive from codeload.github.com (anonymously) and builds only when the archive's files make
// exactly that commit's git tree (Tree), so a moved branch or a changed download never changes what this launcher builds
// and runs. A player may choose another GitHub repository at a branch, tag or commit, or a folder on this PC; that is
// their own code, not checked against a reviewed commit, and is always named so. The default repository is private
// today; players can fetch it once it is public, and until then a local folder works.
internal sealed record SharperSource(string? Folder, string Owner, string Repository, string Ref, string? Tree = null)
{
    // The reviewed Sharper commit (main on 2026-12-16, with start-client, configure-client, check-dev-client,
    // restore-client and joined clients) and its git tree ID.
    internal const string ReviewedCommit = "74de6e48c2c0e6f807167c5231a0bd4f3c5289f4";
    internal const string ReviewedTree = "1105db5e65b51c4c2f277683ab3a2cae9201c3c6";
    internal static readonly SharperSource Default = new(null, "rrfarmer", "EveSharper", ReviewedCommit, ReviewedTree);
    internal const string SettingsFile = "sharper-source.json";
    internal const string FetchedFolder = "sharper-source";
    // Written into a fetched tree and into the tools built from it: the source they came from (Identity).
    internal const string IdentityFile = ".evesharper-source";
    const long MaxArchive = 512L << 20;
    static readonly Regex Name = new(@"^[A-Za-z0-9_.-]{1,100}\z");
    static readonly Regex RefName = new(@"^[A-Za-z0-9_.\-/]{1,200}\z");
    static readonly Regex ObjectId = new(@"^[0-9a-f]{40}\z");
    static readonly string[] Required = ["compose.yaml", "compose.local.yaml", "compose.remote.yaml", "Dockerfile",
        Path.Combine("src", "EveSharper.Tools", "EveSharper.Tools.csproj")];

    internal bool Reviewed => this == Default;

    internal string Describe => Reviewed ? $"Sharper's reviewed commit {Ref[..12]} (github.com/{Owner}/{Repository})"
        : (Folder ?? $"github.com/{Owner}/{Repository} at {Ref}") + " (your choice, not Sharper's reviewed commit)";

    // What a fetched tree and the tools built from it must name to count as this source's.
    internal string Identity => Folder != null ? "folder " + Folder
        : Tree != null ? $"github.com/{Owner}/{Repository} commit {Ref} tree {Tree}" : $"github.com/{Owner}/{Repository} at {Ref}";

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
        if (!File.Exists(path)) return Default;
        var saved = JsonSerializer.Deserialize<SharperSource>(File.ReadAllBytes(path)) ?? throw new InvalidDataException($"Unreadable {path}.");
        saved.Validate();
        return saved;
    }

    internal void Save(string root)
    {
        Validate();
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, SettingsFile);
        if (Reviewed) File.Delete(path);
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
        string target = Path.Combine(root, FetchedFolder);
        string temp = target + "." + Guid.NewGuid().ToString("N");
        progress.Report($"Downloading {Describe}…");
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
            string extracted = Path.Combine(temp, "x");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, extracted), token);
            // GitHub wraps the tree in one folder named after the repository and ref.
            var top = Directory.GetDirectories(extracted);
            if (top.Length != 1 || Directory.GetFiles(extracted).Length != 0) throw new InvalidDataException("Unexpected layout in Sharper's source archive.");
            CheckTree(top[0]);
            File.WriteAllText(Path.Combine(top[0], IdentityFile), Identity);
            string? old = Directory.Exists(target) ? target + ".old-" + Guid.NewGuid().ToString("N") : null;
            if (old != null) Directory.Move(target, old);
            Directory.Move(top[0], target);
            if (old != null) Directory.Delete(old, true);
            progress.Report($"Fetched {Describe}.");
            return target;
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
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
