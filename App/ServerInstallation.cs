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
    public string Runtime(Guid folder) => Path.Combine(root, "versions", folder.ToString("N"));

    public static ServerInstallation ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "Server"));

    public ActiveBuild? Read()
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
            CheckHost(Runtime(active.Folder));
            return active;
        }
    }

    static void CheckHost(string path)
    {
        if (HostFiles.Any(name => !File.Exists(Path.Combine(path, name))))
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
