using System.IO.Compression;
using EveSharper.Launcher;
using static EveSharper.Launcher.SetupRemoval;

internal static class SetupRemovalChecks
{
    internal static void Run(string testRoot)
    {
        string world = Path.Combine(testRoot, "removal-world");
        string At(string name) => Path.Combine(world, name);
        void Put(string name, string text = "fixture")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
            File.WriteAllText(At(name), text);
        }
        void Check(bool ok, string purpose) { if (!ok) throw new Exception(purpose); }
        Put(".evesharper-world", "EveSharper world 2");
        Put("client/tq/start.ini", "build=3724492");
        Put("client/ResFiles/abc");
        Put("client/personal-notes.txt");
        Put("downloads/archive.zip");
        Put("my-other-file");
        Put("world/sharper.env", "SHARPER_PROJECT=sharper-world-abc123");
        Put("world/static.evescache");
        Put("owner.dat");
        Put("local-accounts.json", "[]");
        Put("world-ready", "sharper-world-abc123");
        Put("sharper-source/compose.yaml");
        Put("sharper-tools/EveSharper.Tools.dll");
        using (File.Open(At("world.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            try { SetupRemoval.Remove(world, Parts.Client); throw new Exception("Active client removed"); }
            catch (IOException) { }
        }
        SetupRemoval.Remove(world, Parts.Client);
        Check(SetupRemoval.Removed(world, false) && !Directory.Exists(At("client/tq")) &&
            File.Exists(At("client/personal-notes.txt")) && File.Exists(At("downloads/archive.zip")) &&
            File.Exists(At("sharper-tools/EveSharper.Tools.dll")) && File.Exists(At("world/sharper.env")), "Client removal scope");
        string zip = At("test-repair.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("EVE Online - 3724492/tq/start.ini").Open()))
            writer.Write("build=3724492");
        PlayerAssets.ExtractClient(zip, At("client"), new Progress<string>(), default, PlayerAssets.CanRepairMissingBuild(world, At("client")));
        SetupRemoval.Installed(world, false);
        Check(!SetupRemoval.Removed(world, false) && PlayerAssets.MatchesBuild(At("client")), "Explicit reinstall after removal");
        SetupRemoval.Remove(world, Parts.Server);
        Check(!Directory.Exists(At("sharper-source")) && !Directory.Exists(At("sharper-tools")) && !File.Exists(At("world-ready")) &&
            File.Exists(At("world/sharper.env")) && File.Exists(At("owner.dat")) && File.Exists(At("client/tq/start.ini")), "Keep the world data and client");
        SetupRemoval.Remove(world, Parts.Database);
        Check(!Directory.Exists(At("world")) && !File.Exists(At("owner.dat")) && !File.Exists(At("local-accounts.json")) &&
            File.Exists(At("my-other-file")) && File.Exists(At("downloads/archive.zip")), "Explicit world data removal");
        for (int mask = 1; mask <= 7; mask++)
        {
            world = Path.Combine(testRoot, "components-" + mask);
            var choice = (Parts)mask;
            Put(".evesharper-world", "EveSharper world 2");
            Put("client/tq/start.ini", "build=3724492");
            Put("world-ready", "sharper-world-abc123");
            Put("sharper-tools/EveSharper.Tools.dll");
            Put("world/sharper.env", "SHARPER_PROJECT=sharper-world-abc123");
            Put("owner.dat");
            Put("downloads/keep.zip");
            var connectChoices = AvailableParts(world, false);
            Check(connectChoices == Parts.Client, "Connect owns only the client");
            SetupRemoval.Remove(world, choice);
            Check(File.Exists(At("client/tq/start.ini")) != choice.HasFlag(Parts.Client), "Client selection " + mask);
            Check(File.Exists(At("world-ready")) != choice.HasFlag(Parts.Server) &&
                File.Exists(At("sharper-tools/EveSharper.Tools.dll")) != choice.HasFlag(Parts.Server), "Server selection " + mask);
            Check(File.Exists(At("world/sharper.env")) != choice.HasFlag(Parts.Database) && File.Exists(At("owner.dat")) != choice.HasFlag(Parts.Database) && DatabaseRemoved(world) == choice.HasFlag(Parts.Database), "Database selection " + mask);
            Check(File.Exists(At("downloads/keep.zip")), "Archive preserved");
            Check(Directory.Exists(At("client")) != choice.HasFlag(Parts.Client) && !Directory.Exists(At("Removed setups")),
                "The emptied client folder and the emptied Removed setups folder go " + mask);
        }
        world = Path.Combine(testRoot, "legacy-pending");
        Put(".evesharper-world", "EveSharper world 2");
        Put("world/sharper.env", "SHARPER_PROJECT=sharper-world-abc123");
        Put(".removal-pending.json", System.Text.Json.JsonSerializer.Serialize(new {Id=Guid.NewGuid(), Server=true, Database=true, ClientFolder="client"}));
        Check(PendingParts(world) == (Parts.Server | Parts.Database), "Earlier pending format");
        try { SetupRemoval.Remove(world, Parts.Server); throw new Exception("Different selection resumed a database removal"); } catch (IOException) { }
        Check(File.Exists(At("world/sharper.env")), "Data changed after a different selection");
        SetupRemoval.Remove(world, PendingParts(world));
        Console.WriteLine("Passed client repair, component removal, world lock and Compose world data retention checks.");
    }
}
