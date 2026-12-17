using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// A zip of Sharper's source the player put in the install folder: the zip GitHub's "Download ZIP" gives for a branch, a
// tag or a commit (EveSharper-main.zip), whose files sit under one top folder. GitHub writes the commit it was made from
// as the zip's comment; a zip without one still installs, and is named by its file. The player chose it, so it is their
// own source: the launcher checks it is Sharper's (the projects and tools it builds are there), unpacks it only inside
// its target (no path that leaves it, no links) and builds from it. Made is when its files are dated: its commit's time.
internal sealed record SharperZip(string File, string Sha256, string? Commit, DateTimeOffset Made)
{
    // Sharper's source unpacks to about 130 MB; far more is not a source zip.
    const long MaxUnpacked = 2L << 30;
    static readonly Regex ObjectId = new(@"^[0-9a-f]{40}\z");

    internal string Name => Path.GetFileName(File);

    // The zips in a folder, other than the EVE client and static data downloads the launcher keeps there and a client archive
    // under another name (the client archive's size; ClientFinder checks it).
    internal static string[] In(string folder) => !Directory.Exists(folder) ? []
        : new DirectoryInfo(folder).EnumerateFiles("*.zip").Where(file => !IsDownload(file.Name) && file.Length != PlayerAssets.Client.Bytes)
            .Select(file => file.FullName)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    static bool IsDownload(string name) => name.Equals(PlayerAssets.Client.Name, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(PlayerAssets.Sde.Name, StringComparison.OrdinalIgnoreCase);

    internal static string TwoZips(IEnumerable<string> zips) =>
        "This folder holds more than one zip (" + string.Join(", ", zips.Select(Path.GetFileName)) +
        "). Keep only the Sharper source zip you want to install in it.";

    // The one Sharper zip in a folder, checked; null when it holds none.
    internal static SharperZip? Find(string folder) => In(folder) switch
    {
        [] => null,
        [var zip] => Read(zip),
        var zips => throw new InvalidDataException(TwoZips(zips)),
    };

    // Reads and checks a Sharper zip: its layout, its paths and that it holds Sharper's source, then its SHA-256 and commit.
    internal static SharperZip Read(string path)
    {
        path = Path.GetFullPath(path);
        var made = Check(path);
        using var stream = System.IO.File.OpenRead(path);
        string sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        string? comment = CommentOf(stream)?.Trim();
        return new(path, sha256, comment != null && ObjectId.IsMatch(comment) ? comment : null, made);
    }

    internal static string Sha256Of(string path)
    {
        using var stream = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // Refuses a zip that is not Sharper's source, or that holds a path leaving its folder or a link, with the reason. Returns
    // when it was made: git (and so GitHub) dates every file in it at its commit's time.
    internal static DateTimeOffset Check(string path, string? label = null)
    {
        string name = label ?? Path.GetFileName(path);
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entries = Entries(zip, name).ToArray();
            var files = entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
            var missing = SharperSource.RequiredFiles.Where(file => !files.Contains(file)).ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException($"{name} is not Sharper's source: it has no {string.Join(", ", missing)}.");
            return entries.Max(entry => entry.Entry.LastWriteTime);
        }
        catch (InvalidDataException error) when (!error.Message.StartsWith(name, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{name} is not a zip the launcher can read: {error.Message}", error);
        }
    }

    // Each file entry with its path under the zip's one top folder, refusing anything that would unpack outside it.
    static IEnumerable<(ZipArchiveEntry Entry, string Path)> Entries(ZipArchive zip, string name)
    {
        string? top = null;
        long total = 0;
        var result = new List<(ZipArchiveEntry, string)>();
        foreach (var entry in zip.Entries)
        {
            string full = entry.FullName;
            int slash = full.IndexOf('/');
            if (slash <= 0 || (top ??= full[..slash]) != full[..slash])
                throw new InvalidDataException($"{name} is not Sharper's source: its files do not sit under one top folder as in a GitHub zip.");
            var parts = full.Split('/');
            if (parts.Any(part => part is "." or ".." || part.IndexOfAny(['\\', ':', '\0']) >= 0) || parts[..^1].Any(part => part.Length == 0))
                throw new InvalidDataException($"{name} holds the path {full}, which would unpack outside its folder. Nothing was unpacked.");
            uint unix = (uint)entry.ExternalAttributes >> 16;
            if ((unix & 0xF000) == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"{name} holds a link ({full}). Sharper's source has none; nothing was unpacked.");
            if (full.EndsWith('/')) continue;
            total += entry.Length;
            if (total > MaxUnpacked) throw new InvalidDataException($"{name} unpacks to more than Sharper's source could.");
            result.Add((entry, full[(slash + 1)..]));
        }
        if (top == null) throw new InvalidDataException($"{name} is empty.");
        return result;
    }

    // Unpacks a checked source zip's top folder into target (made new), every file inside it.
    internal static void Extract(string path, string target, string? label = null)
    {
        string name = label ?? Path.GetFileName(path);
        using var zip = ZipFile.OpenRead(path);
        var entries = Entries(zip, name).ToArray();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        foreach (var (entry, rest) in entries)
        {
            string file = Path.GetFullPath(Path.Combine(root, rest.Replace('/', Path.DirectorySeparatorChar)));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{name} holds the path {entry.FullName}, which would unpack outside its folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            entry.ExtractToFile(file, overwrite: false);
        }
    }

    // The zip's comment from its end record; null when it has none.
    static string? CommentOf(Stream stream)
    {
        const int endRecord = 22;
        long length = stream.Length;
        if (length < endRecord) return null;
        int window = (int)Math.Min(length, endRecord + ushort.MaxValue);
        var tail = new byte[window];
        stream.Seek(length - window, SeekOrigin.Begin);
        stream.ReadExactly(tail);
        for (int at = window - endRecord; at >= 0; at--)
        {
            if (tail[at] != 0x50 || tail[at + 1] != 0x4b || tail[at + 2] != 0x05 || tail[at + 3] != 0x06) continue;
            int size = tail[at + 20] | tail[at + 21] << 8;
            if (at + endRecord + size != window) continue;
            return size == 0 ? null : Encoding.UTF8.GetString(tail, at + endRecord, size);
        }
        return null;
    }
}
