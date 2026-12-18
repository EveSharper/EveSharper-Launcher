using System.IO.Compression;
using System.Text.Json;
using EveSharper.Transfer;

// The character importer reads a save from another server (a gamestore.sqlite player save) as the window does: found in an
// installation folder by its version file or by a moved-save setting in its .env, picked directly, or inside a ZIP, then
// its roster and the chosen pilot read through the importer's own SQLite reader.
// server-save.sqlite is such a save: accounts "pilot" (id 7: Ann Example, the deleted Bo Example, Cy Example) and "trader"
// (id 8, no pilots), an NPC with no account, Ann's two skills, one implant, a ship and a researched blueprint, Cy's ship,
// Ann's wallet, and a saved outbox. It has no skill queue, fittings or loyalty point tables.
internal static class ServerSaveChecks
{
    internal static async Task Run(string directory)
    {
        string save = Path.Combine(AppContext.BaseDirectory, "server-save.sqlite");
        string root = Directory.CreateDirectory(Path.Combine(directory, "server-saves")).FullName;
        var none = new ProbeOptions(false, []);

        // An installation folder: its version file names the version the source is labelled with.
        string install = Path.Combine(root, "install");
        Directory.CreateDirectory(Path.Combine(install, "config"));
        File.WriteAllText(Path.Combine(install, "config", "version.json"),
            JsonSerializer.Serialize(new Dictionary<string, string> { [ServerSaveData.VersionKey] = "1.2.3" }));
        Directory.CreateDirectory(Path.Combine(install, "gameStore"));
        File.Copy(save, Path.Combine(install, "gameStore", "gamestore.sqlite"));
        var found = await ImportCatalog.Find([install], default, none);
        var source = Only(found, "Server save 1.2.3 · Native", "An installation folder with its version file");
        Check(source.Format == ImportCatalog.ServerSave && source.Path == Path.Combine(install, "gameStore", "gamestore.sqlite"),
            "An installation folder's save is read from its gameStore folder.");

        // Its roster: player accounts with their pilots by name, no deleted pilot, no NPC.
        var roster = await source.Format.Roster(source, default);
        Check(roster.Select(login => $"{login.Id} {login.Username}: {string.Join(", ", login.Pilots.Select(p => $"{p.Id} {p.Name}"))}")
                .SequenceEqual(["7 pilot: 90000001 Ann Example, 90000003 Cy Example", "8 trader: "]),
            "The roster lists each account with its pilots, leaving out deleted pilots and characters with no account.");

        // The chosen pilot with what the importer carries over, and the sections the save does not have.
        var preview = await source.Format.Prepare(source, [new Selection(90000001, 7, "pilot", "Ann Example")], default);
        var ann = preview.Pilots.Single();
        Check(ann.Name == "Ann Example" && ann.Account == "pilot" && ann.SkillCount == 2 && ann.ImplantCount == 1 && ann.ItemCount == 2
                && ann.BlueprintCount == 1 && ann.BlueprintResearch.Keys.SequenceEqual([1000002L]) && ann.Extra.Keys.SequenceEqual(["wallet"])
                && ann.Extra["wallet"].GetProperty("balance").GetInt64() == 123456 && ann.SourceName == source.Label,
            "A prepared pilot carries its skills, implants, own items, blueprint research and wallet.");
        Check(preview.MissingSections.SequenceEqual(["skill queue", "fittings", "loyalty points"]),
            "The sections the save has no table for are named as missing.");
        await Throws<IOException>(() => source.Format.Prepare(source, [new Selection(90000002, 7, "pilot", "Bo Example")], default),
            "A pilot no longer in the roster is refused.", "The account roster changed");

        // An installation whose .env moves the save to a file of any name.
        string moved = Path.Combine(root, "moved");
        Directory.CreateDirectory(Path.Combine(moved, "server", "src", "gameStore"));
        Directory.CreateDirectory(Path.Combine(moved, "data"));
        File.Copy(save, Path.Combine(moved, "data", "players.sqlite"));
        File.WriteAllText(Path.Combine(moved, ".env"), $"export {ServerSaveData.SaveFileSetting}=\"data/players.sqlite\"\n");
        found = await ImportCatalog.Find([moved], default, none);
        source = Only(found, "Server save · moved · Native", "An installation whose .env moves the save");
        Check(source.Path == Path.Combine(moved, "data", "players.sqlite"), "The save is read where the .env setting moved it.");
        Check((await source.Format.Roster(source, default)).Count == 2, "The moved save's roster is read.");

        // A save picked directly under another name is recognised by its SQLite header.
        string loose = Directory.CreateDirectory(Path.Combine(root, "loose")).FullName;
        File.Copy(save, Path.Combine(loose, "backup.db"));
        found = await ImportCatalog.Find([Path.Combine(loose, "backup.db")], default, none);
        source = Only(found, "Server save · loose", "A save picked directly");
        Check(source.Format == ImportCatalog.ServerSave, "A picked SQLite file is read as a server save.");

        // A ZIP of an installation: labelled with the version file beside the save, read after its integrity check.
        string zip = Path.Combine(root, "backup.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(Path.Combine(install, "config", "version.json"), "server-backup/config/version.json");
            archive.CreateEntryFromFile(save, "server-backup/gameStore/gamestore.sqlite");
        }
        found = await ImportCatalog.Find([zip], default, none);
        source = Only(found, "Server save 1.2.3 · backup.zip", "A ZIP of an installation");
        var zipped = await source.Format.Prepare(source, [new Selection(90000003, 7, "pilot", "Cy Example")], default);
        Check(zipped.Pilots.Single().ItemCount == 1, "A pilot is read from the save inside a ZIP.");

        // A database without the player tables (SQLite reads an empty file as an empty database) names the table it lacks.
        string empty = Path.Combine(root, "empty.sqlite");
        File.WriteAllBytes(empty, []);
        await Throws<InvalidDataException>(() => ImportCatalog.ServerSave.Roster(new Source("empty", empty), default),
            "A database that is not a player save is refused.", "The server save has no accounts table. Check that this is a player save.");
    }

    static Source Only(DiscoveryResult found, string label, string what)
    {
        if (found.Sources.Count != 1 || found.Sources[0].Label != label)
            throw new Exception($"{what} should give the one source \"{label}\", got: {string.Join(", ", found.Sources.Select(s => s.Label))} {found.Note}");
        return found.Sources[0];
    }

    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception("Server save check failed: " + what);
    }

    static async Task Throws<T>(Func<Task> action, string what, string message) where T : Exception
    {
        try { await action(); }
        catch (T ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new Exception("Server save check failed: " + what);
    }
}
