using System.Security.Cryptography;
using System.Text.Json;
using EveSharper.Launcher;

internal static class WorldAssetCatalogChecks
{
    internal static async Task Run(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "optional-assets")).FullName;
        var progress = new Progress<string>();
        string settings = Path.Combine(folder, "appsettings.json");
        await File.WriteAllTextAsync(settings, "{}");
        var empty = await WorldAssetCatalog.Load(folder, folder, progress, default);
        if (empty.MarketPresets.Length != 0 || empty.Portraits != null || Directory.Exists(Path.Combine(folder, "downloads")))
            throw new Exception("A world without an asset catalog should need no optional downloads.");
        var pack = new PlayerAssets.Archive("fixture.json", 10, new string('A', 64));
        async Task<WorldAssetCatalog> Catalog(string fileName)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new WorldAssetCatalog(1, 3724492,
                [new("fixture", "Test fixture", pack with { Name = fileName })], null));
            const string name = "fixture-index.json";
            await File.WriteAllBytesAsync(Path.Combine(folder, name), data);
            var asset = new PlayerAssets.Archive(name, data.Length, Convert.ToHexString(SHA256.HashData(data)));
            await File.WriteAllBytesAsync(settings, JsonSerializer.SerializeToUtf8Bytes(new { Launcher = new { AssetCatalog = asset } }));
            return await WorldAssetCatalog.Load(folder, folder, progress, default);
        }
        if ((await Catalog(pack.Name)).MarketPresets.Single().Id != "fixture") throw new Exception("Missing optional preset.");
        try { await Catalog("../outside.json"); throw new Exception("Unsafe pack filename accepted."); }
        catch (InvalidDataException) { }
        await File.AppendAllTextAsync(Path.Combine(folder, "fixture-index.json"), " ");
        try { await WorldAssetCatalog.Load(folder, folder, progress, default); throw new Exception("Corrupt catalog accepted."); }
        catch (InvalidDataException) { }
    }
}
