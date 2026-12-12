using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// The signed server settings pin the catalog. Packs are data files hosted with the client and SDE.
internal sealed record WorldAssetCatalog(int Schema, int ClientBuild, WorldAssetCatalog.MarketPack[] MarketPresets, PlayerAssets.Archive? Portraits)
{
    internal sealed record MarketPack(string Id, string Name, PlayerAssets.Archive File);
    internal static readonly WorldAssetCatalog Empty = new(1, 3724492, [], null);

    static void CheckFile(PlayerAssets.Archive? file, string suffix, long maximum)
    {
        if (file == null || string.IsNullOrEmpty(file.Name) || !Regex.IsMatch(file.Name, @"\A[a-z0-9][a-z0-9_-]{0,80}" + Regex.Escape(suffix) + @"\z")
            || Regex.IsMatch(file.Name, @"\A(?:con|prn|aux|nul|com[1-9]|lpt[1-9])\.") || file.Bytes <= 0 ||
            file.Bytes > maximum || file.Sha256?.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid file in the world asset catalog.");
    }

    internal static async Task<WorldAssetCatalog> Load(string? runtime, string root, IProgress<string> progress, CancellationToken token)
    {
        if (runtime == null) return Empty;
        using var settings = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(runtime, "appsettings.json"), token));
        if (!settings.RootElement.TryGetProperty("Launcher", out var launcher) || !launcher.TryGetProperty("AssetCatalog", out var entry)) return Empty;
        var index = entry.Deserialize<PlayerAssets.Archive>();
        CheckFile(index, ".json", 512 * 1024);
        var path = await Obtain(index!, root, progress, token);
        await using var stream = File.OpenRead(path);
        await Verify(stream, index!, token);
        var catalog = await JsonSerializer.DeserializeAsync<WorldAssetCatalog>(stream, cancellationToken: token);
        if (catalog is not { Schema: 1, ClientBuild: 3724492, MarketPresets.Length: <= 256 })
            throw new InvalidDataException("This world asset catalog does not match your client.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pack in catalog.MarketPresets)
        {
            if (pack == null || !Regex.IsMatch(pack.Id ?? "", @"\A[a-z0-9][a-z0-9-]{0,63}\z") || !ids.Add(pack.Id!)
                || string.IsNullOrWhiteSpace(pack.Name) || pack.Name.Length > 64 || pack.Name.Any(char.IsControl))
                throw new InvalidDataException("Invalid market preset in the world asset catalog.");
            CheckFile(pack.File, ".json", 128L << 20);
        }
        if (catalog.Portraits != null) CheckFile(catalog.Portraits, ".zip", 5L << 30);
        return catalog;
    }

    internal static async Task Verify(FileStream stream, PlayerAssets.Archive file, CancellationToken token)
    {
        if (stream.Length != file.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The file {file.Name} changed before use.");
        stream.Position = 0;
    }

    internal static Task<string> Obtain(PlayerAssets.Archive file, string root, IProgress<string> progress, CancellationToken token)
    {
        // A digest-specific cache also allows an updated pack to keep its filename.
        string cache = Path.Combine(root, "downloads", "packs", file.Sha256.ToUpperInvariant());
        PlayerAssets.CheckClientPath(root, Path.Combine(cache, file.Name));
        PlayerAssets.CheckClientPath(root, Path.Combine(root, file.Name));
        return PlayerAssets.Obtain(file with { Sha256 = file.Sha256.ToUpperInvariant() }, cache, root, progress, token);
    }
}
