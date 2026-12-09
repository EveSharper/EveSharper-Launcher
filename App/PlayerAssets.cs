using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace EveSharper.Launcher;

internal static class PlayerAssets
{
    internal sealed record Archive(string Name, long Bytes, string Sha256);
    internal static readonly Archive Client = new("EVE Online - 3724492.zip", 33192502857,
        "35A43638C29C46BED76B0B15F46838F889D0A6A23074E8D2159DD6B6EA80D077");
    internal static readonly Archive Sde = new("eve-online-static-data-3720952-jsonl.zip", 99765068,
        "67C37D1149DF4BB4187EDF07DC99EAD3623D6DAA76338AFA346C8F424B892B73");
    const string ArchiveBase = "https://archive.org/download/eve-online-3724492/";
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static void RestoreRetailSettings(string client, string archiveDirectory, string previousAuthority)
    {
        const string retailHash = "F97954837F93412A435DC82E2BDCE6E94C9EF43A34113B5D706A81D59C1F4BD0";
        const string previousSetupHash = "AE40339165DABD0E07A4EF42881F4646AE3AB8A04504B2425F93BC476D21E431";
        const string bundleHash = "54ABC073292AB1B3EA95361D7E9FBC0FDF3C2B74777F0A4E2B6EC26670F0A453";
        var files = new (string Name, int Size, string Retail, string? Previous)[] {
            ("start.ini", 315, retailHash, previousSetupHash),
            ("bin64/cacert.pem", 288740, bundleHash, null),
            ("bin64/packages/certifi/cacert.pem", 288740, bundleHash, null),
            ("bin64/exefile.exe", 1003184, "B6F98F15BF4C578DF70FA69ED2F7F7929FD3B78EF3364F0A82B1C9983DC9FCB7",
                "5A26F6B9838963D6B687D433F4B11CB28BD1CF3A1670AD691D2DF394C88CD575"),
            ("bin64/launchdarkly_stackless_client_sdk.pyd", 11090096, "D6CB5DA272800971842C7601FE7BD615281ED369C57E64378B12E9A25E78E681",
                "6DD06556E3A5E5776F3F37DAFEFEA421E21CC81CA9C831353B104A13AD02E9FF")
        };
        var repairs = new List<(string Path, byte[] Bytes)>();
        string tq = Path.Combine(client, "tq");
        // Verify all replacements before writing any. A retry accepts already restored files.
        var changed = new List<(string Name, int Size, string Retail, string? Previous)>();
        foreach (var file in files)
        {
            string path = Path.Combine(tq, file.Name);
            CheckClientPath(client, path);
            using var input = File.OpenRead(path);
            string hash = Convert.ToHexString(SHA256.HashData(input));
            if (hash == file.Retail) continue;
            if (file.Previous != null && hash != file.Previous)
                throw new InvalidDataException($"{file.Name} has custom changes. Choose a fresh world to keep them.");
            changed.Add(file);
        }
        if (changed.Count == 0) return;
        using var archive = ZipFile.OpenRead(Path.Combine(archiveDirectory, Client.Name));
        foreach (var (name, length, retail, previous) in changed)
        {
            string path = Path.Combine(tq, name);
            var entry = archive.GetEntry("EVE Online - 3724492/tq/" + name);
            if (entry?.Length != length) throw new InvalidDataException($"Missing or invalid retail {name}.");
            using var original = entry.Open();
            var bytes = new byte[length];
            original.ReadExactly(bytes);
            if (original.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != retail)
                throw new InvalidDataException($"The archived {name} failed verification.");
            if (previous == null && !(File.Exists(previousAuthority) &&
                File.ReadAllText(path) == System.Text.Encoding.UTF8.GetString(bytes).TrimEnd() +
                    "\n\n# EveSharper local authority\n" + File.ReadAllText(previousAuthority).Trim() + "\n"))
                throw new InvalidDataException($"{name} has custom changes. Choose a fresh world to keep them.");
            repairs.Add((path, bytes));
        }
        foreach (var (path, bytes) in repairs) ReplaceClientFile(path, bytes);
    }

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

    public static async Task<string> Obtain(Archive archive, string downloads, string? localDirectory,
        IProgress<string> progress, CancellationToken token)
    {
        Directory.CreateDirectory(downloads);
        string cached = Path.Combine(downloads, archive.Name);
        string? local = localDirectory == null ? null : Path.Combine(localDirectory, archive.Name);
        string path = File.Exists(local) ? local! : cached;
        if (File.Exists(path))
        {
            progress.Report($"Verifying {archive.Name}…");
            using var input = File.OpenRead(path);
            if (input.Length != archive.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(archive.Sha256))
                throw new InvalidDataException($"The existing {archive.Name} does not match the archived build.");
            return path;
        }
        RequireSpace(downloads, archive.Bytes);
        string partial = cached + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var response = await Http.GetAsync(ArchiveBase + Uri.EscapeDataString(archive.Name), HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            long total = 0, last = -1;
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    if ((total += count) > archive.Bytes) throw new InvalidDataException("Archive exceeds the expected size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    long percent = total * 100 / archive.Bytes;
                    if (percent != last) { last = percent; progress.Report($"Downloading {archive.Name} · {percent}%"); }
                }
            }
            if (total != archive.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != archive.Sha256)
                throw new InvalidDataException($"Archive integrity check failed for {archive.Name}.");
            File.Move(partial, cached);
            return cached;
        }
        finally { File.Delete(partial); }
    }

    internal static string ClientIn(string root)
    {
        foreach (var name in new[] { "client", "EVE Online - 3724492", "." })
        {
            string path = Path.GetFullPath(Path.Combine(root, name));
            if (MatchesBuild(path)) return path;
        }
        return Path.Combine(root, "client");
    }
    internal static bool HasClient(string folder)
    {
        string tq = Path.Combine(folder, "tq");
        return MatchesBuild(folder) && File.Exists(Path.Combine(tq,"bin64","exefile.exe")) &&
            File.Exists(Path.Combine(tq,"bin64","blue.dll")) && File.Exists(Path.Combine(tq,"bin64","cacert.pem")) &&
            File.Exists(Path.Combine(tq,"bin64","launchdarkly_stackless_client_sdk.pyd")) &&
            File.Exists(Path.Combine(tq,"bin64","packages","certifi","cacert.pem")) && File.Exists(Path.Combine(tq,"code.ccp")) && File.Exists(Path.Combine(folder,"index_tranquility.txt")) &&
            Directory.Exists(Path.Combine(folder,"ResFiles"));
    }

    internal static bool CanRepairMissingBuild(string root, string client) =>
        SetupRemoval.Claimed(root) && !File.Exists(Path.Combine(client, "tq", "start.ini")) &&
        (SetupRemoval.Removed(root, false) || SetupRemoval.HasServer(root) || File.Exists(Path.Combine(root, "client-installed")));

    internal static bool MatchesBuild(string folder)
    {
        string ini = Path.Combine(folder,"tq","start.ini");
        CheckClientPath(folder, ini);
        if (!File.Exists(ini)) return false;
        return new FileInfo(ini).Length < 65536 && File.ReadLines(ini).Any(line => line.Split('=', 2, StringSplitOptions.TrimEntries) is [var key, "3724492"] &&
            key.Equals("build", StringComparison.OrdinalIgnoreCase));
    }

    public static void CheckInstallSpace(string world, string? sources, bool clientOnly = false)
    {
        if (HasClient(ClientIn(world))) return;
        long bytes = MatchesBuild(ClientIn(world)) || CanRepairMissingBuild(world, ClientIn(world)) ? 0 : 52_452_111_953; // Expanded size of the pinned client archive.
        foreach (var archive in clientOnly ? new[] { Client } : new[] { Client, Sde })
            if (!File.Exists(Path.Combine(world, "downloads", archive.Name)) &&
                (sources == null || !File.Exists(Path.Combine(sources, archive.Name))))
                bytes += archive.Bytes;
        RequireSpace(world, bytes);
    }

    static void RequireSpace(string folder, long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
        if (drive.AvailableFreeSpace < bytes + (512L << 20))
            throw new IOException($"{drive.Name} needs at least {(bytes + (512L << 20)) / 1e9:F1} GB free for this step.");
    }

    public static void ExtractPortraits(string zip, string folder, CancellationToken token)
    {
        using var pack = ZipFile.OpenRead(zip);
        var files = pack.Entries.Where(e => System.Text.RegularExpressions.Regex.IsMatch(e.Name, @"^[0-9]{1,18}_[0-9]{1,4}\.jpg\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)).ToArray();
        if (files.Length is 0 or > 200000 || files.Any(e => e.Length is < 4 or > 8 * 1024 * 1024) ||
            files.Sum(e => e.Length) > (5L << 30)) throw new InvalidDataException("Expected a portrait ZIP containing numbered character JPEGs.");
        RequireSpace(Path.GetDirectoryName(folder)!, files.Sum(e => e.Length));
        string temp = folder + "." + Guid.NewGuid().ToString("N"); Directory.CreateDirectory(temp);
        try
        {
            var buffer = new byte[81920];
            foreach (var e in files)
            {
                token.ThrowIfCancellationRequested();
                using var input = e.Open();
                using var file = new FileStream(Path.Combine(temp,e.Name.ToLowerInvariant()),FileMode.CreateNew);
                if (input.ReadByte() != 255 || input.ReadByte() != 216) throw new InvalidDataException("Invalid JPEG in portrait pack.");
                file.WriteByte(255); file.WriteByte(216);
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    if (file.Length + count > e.Length) throw new InvalidDataException("Invalid portrait size.");
                    file.Write(buffer,0,count);
                }
                if (file.Length != e.Length) throw new InvalidDataException("Incomplete portrait.");
            }
            Directory.Move(temp, folder);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp,true); }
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
