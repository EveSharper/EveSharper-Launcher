using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

internal sealed class ServerInstallation(string root)
{
    const long MaxExpandedSize = 256L << 20;
    static readonly Regex FilePart = new(@"^[a-zA-Z0-9._-]+\z");
    static readonly Regex DeviceName = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] HostFiles = ["EveSharper.Host.exe", "EveSharper.Host.dll", "EveSharper.Host.runtimeconfig.json", "EveSharper.Host.deps.json"];
    internal sealed record ActiveBuild(Version Version, Guid Folder);
    string Receipt => Path.Combine(root, "active.json");
    static readonly Guid LooseRoot = new("00000000-0000-0000-0000-000000000001");
    static readonly Guid LooseParent = new("00000000-0000-0000-0000-000000000002");
    public string Runtime(Guid folder) => folder == LooseRoot ? root : folder == LooseParent
        ? Path.GetDirectoryName(root)! : Path.Combine(root, "versions", folder.ToString("N"));

    static bool Complete(string path) => HostFiles.Concat(["EveSharper.Tools.dll", "appsettings.json"]).All(n => File.Exists(Path.Combine(path,n)));
    internal static void UseHostConfiguration(ProcessStartInfo info, string runtime)
    {
        // Sharper and its embedded web servers each construct a .NET host. They must read
        // the same installed package even when the launcher was started from a developer shell.
        foreach (string key in info.Environment.Keys.ToArray())
        {
            string name = key.Replace("__", ":");
            if (name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("EVESHARPER_", StringComparison.OrdinalIgnoreCase))
                name = name[(name.IndexOf('_') + 1)..];
            if (name.StartsWith("EveSharper:", StringComparison.OrdinalIgnoreCase) ||
                name.ToUpperInvariant() is "CONTENTROOT" or "ENVIRONMENT" or "APPLICATIONNAME" or "WEBROOT" or
                    "HOSTINGSTARTUPASSEMBLIES" or "HOSTINGSTARTUPEXCLUDEASSEMBLIES" or "PREVENTHOSTINGSTARTUP" or "STATICWEBASSETS")
                info.Environment.Remove(key);
        }
        string folder = Path.GetFullPath(runtime);
        info.Environment["DOTNET_CONTENTROOT"] = folder;
        info.Environment["ASPNETCORE_CONTENTROOT"] = folder;
    }

    internal static string? LooseServer(string folder) =>
        new[] { Path.Combine(folder,"server"), folder }.FirstOrDefault(Complete);

    internal async Task<bool> AdoptFromInstalled(string folder, ServerInstallation known, CancellationToken token)
    {
        if (Read() != null || LooseServer(folder) is not { } loose || known.Read() is not { } build) return false;
        string original = known.Runtime(build.Folder);
        foreach (string file in Directory.EnumerateFiles(original, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(loose, Path.GetRelativePath(original,file));
            PlayerAssets.CheckClientPath(loose, target);
            if (!File.Exists(target) || new FileInfo(file).Length != new FileInfo(target).Length) return false;
            using var a = File.OpenRead(file); using var b = File.OpenRead(target);
            if (!await EqualBytes(a,b,token)) return false;
        }
        MarkAdopted(loose, build.Version);
        return true;
    }

    static async Task<bool> EqualBytes(Stream a, Stream b, CancellationToken token)
    {
        var left = new byte[81920]; var right = new byte[left.Length];
        int n;
        while ((n = await a.ReadAsync(left, token)) > 0)
        {
            await b.ReadExactlyAsync(right.AsMemory(0,n), token);
            if (!left.AsSpan(0,n).SequenceEqual(right.AsSpan(0,n))) return false;
        }
        return b.ReadByte() == -1;
    }

    void MarkAdopted(string loose, Version version)
    {
        Directory.CreateDirectory(root);
        using var updateLock = new FileStream(Path.Combine(root,"update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (Read() != null) return;
        string pending = Path.Combine(root,Guid.NewGuid().ToString("N")+".json");
        try { WriteReceipt(new ActiveBuild(version,Path.GetFullPath(loose) == Path.GetFullPath(root) ? LooseRoot : LooseParent),pending); File.Move(pending, Receipt); }
        finally { File.Delete(pending); }
    }

    internal async Task AdoptVerifiedZip(string loose, Version version, Func<string,CancellationToken,Task> copy, CancellationToken token)
    {
        string zip = Path.Combine(Path.GetTempPath(), $"evesharper-check-{Guid.NewGuid():N}.zip");
        try
        {
            await copy(zip, token);
            using var archive = ZipFile.OpenRead(zip);
            foreach (var entry in archive.Entries)
            {
                var parts = entry.FullName.Split('/');
                if (parts.Any(p => !FilePart.IsMatch(p) || p.EndsWith('.') || DeviceName.IsMatch(p))) throw new IOException("Invalid server archive path.");
                string file = Path.Combine(loose, Path.Combine(parts));
                PlayerAssets.CheckClientPath(loose,file);
                if (!File.Exists(file) || entry.Length != new FileInfo(file).Length) throw new IOException("Existing server files differ from the selected release: " + entry.FullName);
                using var a = entry.Open(); using var b = File.OpenRead(file);
                if (!await EqualBytes(a,b,token)) throw new IOException("Existing server files differ from the selected release: " + entry.FullName);
            }
            MarkAdopted(loose, version);
        }
        finally { File.Delete(zip); }
    }

    public static ServerInstallation ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "Server"));

    public ActiveBuild? Read()
    {
        var active = Recorded();
        return active != null && Complete(Runtime(active.Folder)) ? active : null;
    }

    ActiveBuild? Recorded()
    {
        FileStream stream;
        try { stream = new FileStream(Receipt, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (stream)
        {
            var active = JsonSerializer.Deserialize<ActiveBuild>(stream);
            if (active?.Version == null || active.Version.Build < 0 || active.Version.Revision >= 0 || active.Folder == Guid.Empty)
                throw new InvalidDataException("The installed server version record could not be read.");
            return active;
        }
    }

    static void CheckHost(string path)
    {
        if (!Complete(path))
            throw new InvalidDataException("The server runtime is missing required host files.");
    }

    public void RestoreAfterFailedSetup(ActiveBuild previous, ActiveBuild failed)
    {
        using var updateLock = new FileStream(Path.Combine(root,"update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (Read() != failed) return;
        CheckHost(Runtime(previous.Folder));
        string pending = Path.Combine(root,Guid.NewGuid().ToString("N") + ".json");
        try { WriteReceipt(previous,pending); File.Move(pending, Receipt, overwrite:true); }
        finally { File.Delete(pending); }
    }

    static void WriteReceipt(ActiveBuild build, string path)
    {
        using var stream = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(stream,build); stream.Flush(flushToDisk:true);
    }

    // The pointer changes only after the new signed runtime is fully on disk.
    public Task Install(ServerFeed feed, Version version, CancellationToken token) =>
        Install(version, (path, ct) => feed.Download(version, path, ct), token);

    public async Task Install(Version version, Func<string,CancellationToken,Task> copy, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        using var updateLock = new FileStream(Path.Combine(root, "update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (Read()?.Version >= version) return;
        if (Recorded()?.Version > version) throw new IOException("Repair requires the installed server version or a newer signed release.");
        var id = Guid.NewGuid();
        string runtime = Runtime(id);
        string zip = Path.Combine(root, $"{id:N}.zip");
        string pending = Path.Combine(root, $"{id:N}.json");
        bool activated = false;
        try
        {
            await copy(zip, token).ConfigureAwait(false);
            Directory.CreateDirectory(runtime);
            await Task.Run(() => Extract(zip, runtime, token), token).ConfigureAwait(false);
            CheckHost(runtime);
            WriteReceipt(new ActiveBuild(version,id),pending);
            token.ThrowIfCancellationRequested();
            File.Move(pending, Receipt, overwrite: true);
            activated = true;
        }
        finally
        {
            if (!activated && Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true);
            File.Delete(pending);
            File.Delete(zip);
        }
    }

    static void Extract(string zip, string folder, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zip);
        var buffer = new byte[81920];
        long remaining = MaxExpandedSize;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var parts = entry.FullName.Split('/');
            if (parts.Any(p => !FilePart.IsMatch(p) || p.EndsWith('.') || DeviceName.IsMatch(p)) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The release contains an unsupported file path.");
            if (entry.Length > remaining) throw new InvalidDataException("Expanded server exceeds the release size limit.");
            string path = Path.Combine(folder, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long written = 0;
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                written += count;
                if (written > entry.Length) throw new InvalidDataException("The release contains an invalid file size.");
                output.Write(buffer, 0, count);
            }
            if (written != entry.Length) throw new InvalidDataException("The server archive is incomplete.");
            remaining -= written;
        }
    }
}
