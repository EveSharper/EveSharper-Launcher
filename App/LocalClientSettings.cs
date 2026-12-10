using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

internal sealed record LocalClientSettings(string CryptoPack, bool ExplicitTlsSetting = false)
{
    internal const string LocalServer = "127.0.0.1";
    internal const string CrashSink = "http://local@127.0.0.1:26002/1";

    public static LocalClientSettings? FromPackage(string runtime) => FromFile(Path.Combine(runtime, "appsettings.json"));

    internal static LocalClientSettings? FromFile(string path)
    {
        using var settings = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = settings.RootElement;
        if (!root.TryGetProperty("EveSharper", out var server)) return null;
        bool explicitTls = server.TryGetProperty("UseTls", out var tls);
        if (explicitTls ? tls.GetBoolean() :
            !server.TryGetProperty("LocalPlaintext", out var mode) || !mode.GetBoolean()) return null;

        // The signed 0.1.2 package selected Placebo through its setup tool.
        string? pack = root.TryGetProperty("Launcher", out var launcher) && launcher.TryGetProperty("ClientCryptoPack", out var value)
            ? value.GetString() : "Placebo";
        if (pack is not ("Placebo" or "CryptoAPI"))
            throw new InvalidDataException("This server package requests an unsupported client crypto mode.");
        return new(pack, explicitTls);
    }

    public void Prepare(string client, string archiveDirectory, string previousAuthority)
    {
        PlayerAssets.RestoreRetailSettings(client, archiveDirectory, previousAuthority);
        ApplyPreferences(client);
    }

    internal void ApplyPreferences(string client)
    {
        var tq = Path.Combine(client, "tq");
        var cache = Path.Combine(tq, "cache");
        var common = Path.Combine(tq, "common.ini");
        var prefs = Path.Combine(cache, "prefs.ini");
        PlayerAssets.CheckClientPath(client, common);
        PlayerAssets.CheckClientPath(client, prefs);
        SetValues(common, new(StringComparer.OrdinalIgnoreCase) { ["server"] = LocalServer, ["cryptoPack"] = CryptoPack });
        Directory.CreateDirectory(cache);
        // Build 3724492 with /LUA:OFF uses cache:/prefs.ini for global preferences.
        SetValues(prefs, new(StringComparer.OrdinalIgnoreCase) {
            ["chatserver_disable_tls"] = "1", ["breakpadUpload"] = "0", ["sentry_io_dsn"] = CrashSink
        });
    }

    static void SetValues(string path, Dictionary<string,string> values)
    {
        // Latin1 round-trips the existing bytes, including text in a player's local encoding.
        byte[] bytes = File.Exists(path) ? File.ReadAllBytes(path) : [];
        bool bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string original = Encoding.Latin1.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        string newline = Regex.Match(original, @"\r\n|\n|\r").Value;
        if (newline.Length == 0) newline = "\r\n";
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new StringBuilder();
        foreach (Match match in Regex.Matches(original, @"[^\r\n]*(?:\r\n|\n|\r)|[^\r\n]+$"))
        {
            string line = match.Value.TrimEnd('\r', '\n');
            int equals = line.IndexOf('=');
            string key = equals < 0 ? "" : line[..equals].Trim();
            if (!values.TryGetValue(key, out var wanted)) { output.Append(match.Value); continue; }
            if (!found.Add(key)) continue;
            string canonical = values.Keys.First(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (line[..equals] == canonical && line[(equals + 1)..] == wanted) output.Append(match.Value);
            else output.Append(canonical).Append('=').Append(wanted).Append(match.Value.AsSpan(line.Length));
        }
        foreach (var (key, value) in values)
        {
            if (found.Contains(key)) continue;
            if (output.Length > 0 && output[^1] is not ('\n' or '\r')) output.Append(newline);
            output.Append(key).Append('=').Append(value).Append(newline);
        }
        string result = output.ToString();
        if (result == original) return;
        byte[] body = Encoding.Latin1.GetBytes(result);
        PlayerAssets.ReplaceClientFile(path, bom ? [.. Encoding.UTF8.Preamble, .. body] : body);
    }
}
