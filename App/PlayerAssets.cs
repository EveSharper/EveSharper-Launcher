using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace EveSharper.Launcher;

internal static class PlayerAssets
{
    // Url: where to download it when it is not on the EVE archive.
    internal sealed record Archive(string Name, long Bytes, string Sha256, string? Url = null)
    {
        // Where the archive may be downloaded from, in the order tried; the pinned SHA-256 decides, not the source.
        internal IReadOnlyList<Uri> Sources { get; init; } = [];
        // Data nodes of an archive.org source that its metadata does not name, used only when they send the same file.
        internal IReadOnlyList<Uri> ExtraNodes { get; init; } = [];
        // The bytes its files take once unpacked, where an install unpacks it beside other steps; 0 when not counted.
        internal long UnpackedBytes { get; init; }
        internal ChunkList? Chunks { get; init; }
    }

    internal static readonly Archive Client = WithSources(new("EVE Online - 3724492.zip", 33192502857,
        "35A43638C29C46BED76B0B15F46838F889D0A6A23074E8D2159DD6B6EA80D077"), "client-archive.json");
    internal const string ArchiveBase = "https://archive.org/download/eve-online-3724492/";

    sealed record SourcesFile(string Name, long Bytes, string Sha256, List<string> Sources, List<string>? ExtraNodes, long ChunkBytes, List<string> Chunks);

    // The archive with the sources, extra data nodes and per-chunk SHA-256 list of the embedded file, which must name the
    // same archive.
    // tools/client-chunks.py fills the chunk list from a verified copy of the archive.
    static Archive WithSources(Archive archive, string resource)
    {
        using var stream = typeof(PlayerAssets).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException($"Missing launcher resource {resource}.");
        var file = JsonSerializer.Deserialize<SourcesFile>(stream, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException($"{resource} is empty.");
        if (file.Name != archive.Name || file.Bytes != archive.Bytes || !file.Sha256.Equals(archive.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{resource} describes another archive than the pinned {archive.Name}.");
        if (file.Sources is not { Count: > 0 } || file.ChunkBytes <= 0 || file.Chunks is null ||
            file.Chunks.Count != 0 && (file.Chunks.Count != (file.Bytes + file.ChunkBytes - 1) / file.ChunkBytes ||
                file.Chunks.Any(hash => hash.Length != 64 || !hash.All(Uri.IsHexDigit))))
            throw new InvalidDataException($"{resource} needs sources, a chunk size and one SHA-256 per chunk (or none).");
        var extraNodes = (file.ExtraNodes ?? []).Select(url => Uri.TryCreate(url, UriKind.Absolute, out var node) && node.Scheme == Uri.UriSchemeHttps ? node
            : throw new InvalidDataException($"{resource} names an extra node that is not an https URL: {url}")).ToList();
        return archive with
        {
            Sources = file.Sources.Select(url => new Uri(url, UriKind.Absolute)).ToList(),
            ExtraNodes = extraNodes,
            Chunks = file.Chunks.Count == 0 ? null : new ChunkList(file.ChunkBytes, file.Chunks)
        };
    }

    // A source the player names: an http(s) URL, or null for a file path.
    internal static Uri? DownloadUrl(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp) ? url : null;
    internal static readonly Archive Sde = new("eve-online-static-data-3720952-jsonl.zip", 99765068,
        "67C37D1149DF4BB4187EDF07DC99EAD3623D6DAA76338AFA346C8F424B892B73");
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    internal static void CheckClientPath(string client, string path)
    {
        var current = Path.GetFullPath(client);
        foreach (string part in ("." + Path.DirectorySeparatorChar + Path.GetRelativePath(current, path)).Split(Path.DirectorySeparatorChar))
        {
            if (part == ".." || Path.IsPathRooted(part)) throw new InvalidDataException("Unexpected client path.");
            current = Path.GetFullPath(Path.Combine(current, part));
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"The dedicated client contains a linked path: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static void ReplaceClientFile(string path, byte[] bytes)
    {
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(staging, bytes); File.Move(staging, path, overwrite: true); }
        finally { File.Delete(staging); }
    }

    // The archive from the downloads or local folder, else downloaded: from the player's URL first when given, then
    // from the archive's sources.
    public static async Task<string> Obtain(Archive archive, string downloads, string? localDirectory,
        IProgress<string> progress, CancellationToken token, Uri? playerSource = null)
    {
        Directory.CreateDirectory(downloads);
        string cached = Path.Combine(downloads, archive.Name);
        string? local = localDirectory == null ? null : Path.Combine(localDirectory, archive.Name);
        string path = File.Exists(local) ? local! : cached;
        if (File.Exists(path))
        {
            progress.Report($"Verifying {archive.Name}…");
            if (!await Matches(archive, path, token))
                throw new InvalidDataException($"The existing {archive.Name} does not match the pinned download.");
            return path;
        }
        RequireSpace(downloads, archive.Bytes - ArchiveDownload.OnDisk(cached));
        IReadOnlyList<Uri> pinned = archive.Sources.Count > 0 ? archive.Sources : [new Uri(archive.Url ?? ArchiveBase + Uri.EscapeDataString(archive.Name))];
        await new ArchiveDownload(Http) { Chunks = archive.Chunks, ExtraNodes = archive.ExtraNodes }.Fetch(playerSource == null ? pinned : [playerSource, .. pinned], cached,
            archive.Bytes, archive.Sha256, done => progress.Report(done.Describe(archive.Name)), progress.Report, token);
        File.WriteAllText(DownloadedMark(cached), archive.Sha256);
        return cached;
    }

    // Beside an archive the launcher downloaded itself: an archive without it (one the player put in the folder, also in
    // downloads, or one an earlier launcher downloaded) is never deleted by the launcher.
    static string DownloadedMark(string archive) => archive + ".downloaded";

    // Deletes an archive the launcher downloaded itself once nothing needs it; any other file stays.
    internal static void DiscardDownload(string archive)
    {
        string mark = DownloadedMark(archive);
        if (!File.Exists(mark)) return;
        File.Delete(archive);
        File.Delete(mark);
    }

    // Every file of a verified client archive is in the client folder at its size: what the check after unpacking
    // asks before the archive may go.
    internal static bool Unpacked(string zip, string folder, CancellationToken token)
    {
        const string top = "EVE Online - 3724492/";
        using var archive = ZipFile.OpenRead(zip);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Name.Length == 0 || !entry.FullName.StartsWith(top, StringComparison.Ordinal)) continue;
            var file = new FileInfo(Path.Combine(folder, entry.FullName[top.Length..]));
            if (!file.Exists || file.Length != entry.Length) return false;
        }
        return true;
    }

    // A file holds the archive: its exact size and pinned SHA-256, whatever its name.
    internal static async Task<bool> Matches(Archive archive, string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        return input.Length == archive.Bytes && Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(archive.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    // The client folder of an install folder: a client the player already had there and the launcher uses in place (recorded
    // by ClientFinder), else the launcher's own client folder or one an earlier launcher used. A client the player chose
    // outside the install folder stays its client while the record names it, even when it is gone: nothing is installed
    // in its place until the player chooses again or removes it.
    internal static string ClientIn(string root)
    {
        if (ClientFinder.Recorded(root) is { } found && (MatchesBuild(found) || ClientFinder.Chosen(root))) return found;
        foreach (var name in new[] { "client", "EVE Online - 3724492", "." })
        {
            string path = Path.GetFullPath(Path.Combine(root, name));
            if (MatchesBuild(path)) return path;
        }
        return Path.Combine(root, "client");
    }

    // The files every client of the build holds, relative to its folder; ResFiles is a folder.
    static readonly string[] Needed = [@"tq\bin64\exefile.exe", @"tq\bin64\blue.dll", @"tq\bin64\cacert.pem",
        @"tq\bin64\launchdarkly_stackless_client_sdk.pyd", @"tq\bin64\packages\certifi\cacert.pem", @"tq\code.ccp", "index_tranquility.txt", "ResFiles"];
    // The needed files a client folder lacks.
    internal static IReadOnlyList<string> MissingFiles(string folder) => Needed.Select(name => name.Replace('\\', Path.DirectorySeparatorChar))
        .Where(name => name == "ResFiles" ? !Directory.Exists(Path.Combine(folder, name)) : !File.Exists(Path.Combine(folder, name))).ToList();

    internal static bool HasClient(string folder) => MatchesBuild(folder) && MissingFiles(folder).Count == 0;

    internal static bool CanRepairMissingBuild(string root, string client) =>
        SetupRemoval.Claimed(root) && !File.Exists(Path.Combine(client, "tq", "start.ini")) &&
        (SetupRemoval.Removed(root, false) || SetupRemoval.HasServer(root) || File.Exists(Path.Combine(root, "client-installed")));

    internal static bool MatchesBuild(string folder) => BuildOf(folder) == "3724492";

    // The build a client folder's tq\start.ini names, or null when it names none.
    internal static string? BuildOf(string folder)
    {
        string ini = Path.Combine(folder,"tq","start.ini");
        CheckClientPath(folder, ini);
        if (!File.Exists(ini) || new FileInfo(ini).Length >= 65536) return null;
        return File.ReadLines(ini).Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
            .FirstOrDefault(pair => pair is [var key, _] && key.Equals("build", StringComparison.OrdinalIgnoreCase))?[1];
    }

    // A client or client archive found in the install folder is used in place or named, never downloaded, so it needs no
    // room here; unpacking a found archive checks the room its files take.
    // besides: what other steps of the same install write to the folder's disk while the client downloads and unpacks.
    public static void CheckInstallSpace(string world, string? sources, bool clientOnly = false, Archive? client = null, long besides = 0)
    {
        client ??= Client;
        bool installed = HasClient(ClientIn(world));
        bool found = !installed && ClientFinder.Scan(world, client).Paths.Any();
        long unpacked = installed || found || MatchesBuild(ClientIn(world)) || CanRepairMissingBuild(world, ClientIn(world)) ? 0 : ClientUnpackedBytes;
        long download = 0;
        foreach (var archive in clientOnly ? new[] { client } : new[] { client, Sde })
            if (!((installed || found) && archive == client) && !File.Exists(Path.Combine(world, "downloads", archive.Name)) &&
                (sources == null || !File.Exists(Path.Combine(sources, archive.Name))))
                download += archive.Bytes - ArchiveDownload.OnDisk(Path.Combine(world, "downloads", archive.Name));
        if (installed && download + besides == 0) return;
        // Both are on the disk while the client unpacks; the download goes once the unpacked client passes its check.
        RequireSpace(world, unpacked + download + besides, unpacked == 0 || download == 0 ? null :
            $"{Gigabytes(download)} for the downloads and {Gigabytes(unpacked)} for the unpacked client" +
            (besides == 0 ? "" : $", and {Gigabytes(besides)} for the .NET SDK that builds Sharper's tools beside them") +
            $". The client download is deleted once the client is unpacked and checked, so the install keeps {Gigabytes(unpacked + besides)}.");
    }

    // The unpacked size of the pinned client archive.
    internal const long ClientUnpackedBytes = 52_452_111_953;
    internal static string Gigabytes(long bytes) => Numbers.Text($"{bytes / 1e9:F1} GB");

    static void RequireSpace(string folder, long bytes, string? why = null)
    {
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
        if (drive.AvailableFreeSpace < bytes + (512L << 20))
            throw new IOException($"{drive.Name} needs at least {Gigabytes(bytes + (512L << 20))} free for this step{(why == null ? "." : ": " + why)}");
    }

    // Called with a hash-verified archive. Extract only into a new launcher-owned directory.
    public static void ExtractClient(string zip, string folder, IProgress<string> progress, CancellationToken token, bool restoreMissingBuild = false)
    {
        if (Directory.Exists(folder))
        {
            if (!MatchesBuild(folder) && !restoreMissingBuild) throw new IOException("The existing client does not identify itself as build 3724492.");
            using var verified = ZipFile.OpenRead(zip);
            var missing = new List<(ZipArchiveEntry Entry,string Target)>();
            const string top = "EVE Online - 3724492/";
            foreach (var e in verified.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!e.FullName.StartsWith(top, StringComparison.Ordinal)) throw new InvalidDataException("Unexpected client archive layout.");
                if (e.Name.Length == 0) continue;
                string target = Path.GetFullPath(Path.Combine(folder, e.FullName[top.Length..]));
                CheckClientPath(folder, target);
                if (!File.Exists(target)) missing.Add((e, target));
            }
            RequireSpace(folder, missing.Sum(pair => pair.Entry.Length));
            foreach (var (entry,target) in missing)
            {
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".partial";
                try { entry.ExtractToFile(temp); File.Move(temp,target); }
                finally { File.Delete(temp); }
            }
            return;
        }
        using var archive = ZipFile.OpenRead(zip);
        RequireSpace(Path.GetDirectoryName(folder)!, archive.Entries.Sum(e => e.Length));
        string staged = folder + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staged);
        const string prefix = "EVE Online - 3724492/";
        try
        {
            int current = 0;
            foreach (var e in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!e.FullName.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Unexpected client archive layout.");
                var name = e.FullName[prefix.Length..];
                if (name.Length > 0)
                {
                    var target = Path.GetFullPath(Path.Combine(staged, name));
                    if (name.Contains(':') || !target.StartsWith(staged + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unexpected client archive path.");
                    if (e.Name.Length == 0) Directory.CreateDirectory(target);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        e.ExtractToFile(target, overwrite: false);
                    }
                }
                if (++current % 1024 == 0) progress.Report($"Extracting EVE client · {current * 100 / archive.Entries.Count}%");
            }
            Directory.Move(staged, folder);
        }
        finally { if (Directory.Exists(staged)) Directory.Delete(staged, true); }
    }
}
