using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveSharper.Launcher;

// Installation receipts stay separate. A path or port can be half typed without becoming active.
internal sealed class LauncherPreferences
{
    readonly string file;
    readonly object gate = new();
    readonly SemaphoreSlim writer = new(1, 1);
    readonly Dictionary<string, string> values;
    readonly Dictionary<string, string> dirty = new();
    internal string? ReadError { get; }

    internal LauncherPreferences(string directory)
    {
        file = Path.Combine(directory, "launcher-preferences.json");
        try { values = Read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { values = new(); ReadError = e.Message; }
    }

    Dictionary<string, string> Read()
    {
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(input) ?? throw new JsonException("Empty preferences file.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal string? Get(string key) { lock (gate) return values.GetValueOrDefault(key); }
    internal IReadOnlyDictionary<string, string> All() { lock (gate) return new Dictionary<string, string>(values); }
    internal bool GetBool(string key, bool fallback) => bool.TryParse(Get(key), out var v) ? v : fallback;
    internal void Set(string key, string value)
    {
        lock (gate)
        {
            if (values.GetValueOrDefault(key) == value) return;
            values[key] = dirty[key] = value;
        }
    }

    static string Id(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Endpoint(string? address, string? port)
    {
        string p = port?.Trim() ?? "";
        if (ushort.TryParse(p, out var n)) p = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "join.tls." + Id((address?.Trim().ToLowerInvariant() ?? "") + "\n" + p);
    }
    internal static string World(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return "world." + Id(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path) + ".";
    }

    internal async Task FlushAsync()
    {
        await writer.WaitAsync().ConfigureAwait(false);
        try
        {
            Dictionary<string, string> changes;
            lock (gate) { if (dirty.Count == 0) return; changes = new(dirty); }
            await Task.Run(() => Write(changes)).ConfigureAwait(false);
            lock (gate) foreach (var (key, value) in changes)
                if (dirty.GetValueOrDefault(key) == value) dirty.Remove(key);
        }
        finally { writer.Release(); }
    }

    void Write(Dictionary<string, string> changes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Two launcher windows may edit different fields of the same profile.
        FileStream LockFile() => new(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FileStream lease;
        for (int attempt = 0; ; attempt++)
        {
            try { lease = LockFile(); break; }
            catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
        using (lease)
        {
            var combined = Read();
            foreach (var (key, value) in changes) combined[key] = value;
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { JsonSerializer.Serialize(output, combined); output.Flush(true); }
                File.Move(temp, file, true);
            }
            finally { File.Delete(temp); }
        }
    }
}
