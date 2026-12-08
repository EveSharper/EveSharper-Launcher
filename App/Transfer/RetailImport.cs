using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace EveSharper.Transfer;

internal sealed record RetailRelease(string Url, string Sha256);
internal sealed record RetailResult(string Snapshot, bool Incomplete);

internal sealed class RetailImport(string installation, string snapshots, HttpClient http, Uri? localPreviewFeed = null)
{
    static readonly HttpClient Downloads = new();
    public static RetailImport Installed(Uri? localPreviewFeed = null) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "Retail imports"), Downloads, localPreviewFeed);

    public async Task<RetailResult> Export(Action<string> progress, CancellationToken token)
    {
        await using var config = typeof(RetailImport).Assembly.GetManifestResourceStream("retail-release.json")
            ?? throw new IOException("The launcher is missing its retail helper release settings.");
        var release = await JsonSerializer.DeserializeAsync<RetailRelease>(config, cancellationToken: token);
        if (release?.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            !Uri.TryCreate(release.Url, UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback))
            throw new InvalidDataException("Invalid retail helper release settings.");
        if (localPreviewFeed != null) url = localPreviewFeed;
        string folder = Path.Combine(installation, "tools", "eve-console", hash.ToLowerInvariant());
        Directory.CreateDirectory(folder);
        string exe = Path.Combine(folder, "EveConsole.Export.exe");
        if (!await Matches(exe, hash, token)) {
            progress("Downloading EVE Console…");
            string staging = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".download");
            try {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                await using (var input = await response.Content.ReadAsStreamAsync(token))
                await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    var buffer = new byte[81920];
                    long size = 0;
                    int count;
                    while ((count = await input.ReadAsync(buffer, token)) != 0) {
                        size += count;
                        if (size > 256L << 20) throw new InvalidDataException("Retail helper exceeds the download size limit.");
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                    }
                }
                if (!await Matches(staging, hash, token)) throw new InvalidDataException("Retail helper checksum mismatch. The download was discarded.");
                try { File.Move(staging, exe, overwrite: true); }
                catch (IOException) { if (!await Matches(exe, hash, token)) throw; }
            }
            finally { File.Delete(staging); }
        }
        // Hold the verified binary read-only through process creation and execution.
        await using var pinned = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!await Matches(pinned, hash, token)) throw new InvalidDataException("Retail helper changed before startup.");
        Directory.CreateDirectory(snapshots);
        string session = Directory.CreateDirectory(Path.Combine(snapshots, Guid.NewGuid().ToString("N"))).FullName;
        string snapshot = Path.Combine(session, "Tranquility.zip");
        var start = new ProcessStartInfo(exe) {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("export-character"); start.ArgumentList.Add("--output"); start.ArgumentList.Add(snapshot);
        bool keep = false;
        try {
            progress("Starting EVE Console…");
            token.ThrowIfCancellationRequested();
            using var child = Process.Start(start) ?? throw new IOException("Could not start EVE Console.");
            var errors = child.StandardError.ReadToEndAsync();
            try {
                while (await child.StandardOutput.ReadLineAsync(token) is string line) {
                    if (line.Length is > 0 and < 240) progress(line);
                }
                await child.WaitForExitAsync(token);
            }
            finally {
                if (!child.HasExited) { try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
                await child.WaitForExitAsync();
            }
            string error = (await errors).Trim();
            if (child.ExitCode == 3) throw new IOException("Retail sign-in was cancelled or timed out.");
            if (child.ExitCode is not (0 or 2) || !File.Exists(snapshot))
                throw new IOException(error.Length is > 0 and < 260 ? error : "EVE Console did not complete the export.");
            keep = true;
            return new(snapshot, child.ExitCode == 2);
        } finally {
            if (!keep) Directory.Delete(session, recursive: true);
        }
    }

    static async Task<bool> Matches(string path, string hash, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        return await Matches(input, hash, token);
    }
    static async Task<bool> Matches(Stream input, string hash, CancellationToken token) =>
        string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, token)), hash, StringComparison.OrdinalIgnoreCase);
}
