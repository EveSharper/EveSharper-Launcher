using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using EveSharper.Launcher;

// A client the player already put in the install folder is used and never downloaded again: an unpacked client folder at
// any depth in place, a client archive under any name once its SHA-256 matches; a wrong or damaged one is named and
// nothing is downloaded. The client archive here is a small one with the real archive's layout; its download address
// is one the launcher cannot fetch, so any download attempt fails the check.
internal static partial class HostingChecks
{
    // The files of a client of build 3724492 (empty, as FakeInstall writes them), relative to the client folder.
    static readonly string[] ClientFiles = ["tq/start.ini", "tq/bin64/exefile.exe", "tq/bin64/blue.dll", "tq/bin64/cacert.pem",
        "tq/bin64/launchdarkly_stackless_client_sdk.pyd", "tq/bin64/packages/certifi/cacert.pem", "tq/code.ccp", "index_tranquility.txt", "ResFiles/0a/0abc"];

    static void PutClient(string folder, string build = "3724492")
    {
        foreach (var file in ClientFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), file == "tq/start.ini" ? $"[main]\nbuild = {build}\n" : "");
        }
    }

    // A claimed install folder with the runtime and built tools but no client.
    static void InstallWithoutClient(string root) => Directory.Delete(FakeInstall(root), true);

    static byte[] ClientZip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var file in ClientFiles)
            {
                using var writer = new StreamWriter(zip.CreateEntry("EVE Online - 3724492/" + file, CompressionLevel.NoCompression).Open());
                writer.Write(file == "tq/start.ini" ? "[main]\nbuild = 3724492\n" : "contents of " + file);
            }
        return stream.ToArray();
    }

    static PlayerAssets.Archive Pinned(byte[] zip) =>
        new(PlayerAssets.Client.Name, zip.Length, Convert.ToHexString(SHA256.HashData(zip)), "file:///no-download-in-this-check");

    [SupportedOSPlatform("windows")]
    static async Task ExistingClient(string root)
    {
        var docker = Engine(new FakeRunner(DockerReplies()));
        byte[] zip = ClientZip();
        var archive = Pinned(zip);

        // A renamed client archive in a subfolder is found by its hash and unpacked; a file of the same size with other
        // contents beside it is not taken.
        string renamed = Path.Combine(root, "renamed");
        InstallWithoutClient(renamed);
        string backups = Directory.CreateDirectory(Path.Combine(renamed, "my backups")).FullName;
        byte[] changed = (byte[])zip.Clone();
        int at = Encoding.ASCII.GetString(changed).IndexOf("contents of tq/bin64/blue.dll", StringComparison.Ordinal);
        changed[at] ^= 0x20;
        File.WriteAllBytes(Path.Combine(backups, "a copy.zip"), changed);
        File.WriteAllBytes(Path.Combine(backups, "eve 2026.zip"), zip);
        var said = new List<string>();
        var world = new PlayerWorld(renamed, new SyncProgress(said), null, new FakeRunner(_ => Ok), docker) { ClientArchive = archive };
        await world.InstallClient(default);
        Check(world.ClientInstalled && world.Client == Path.Combine(renamed, "client") &&
            File.ReadAllText(Path.Combine(renamed, "client", "tq", "bin64", "blue.dll")) == "contents of tq/bin64/blue.dll",
            "A client archive under another name is found by its SHA-256 and unpacked into the client folder.");
        Check(said.Contains(@"Using the EVE client archive found in my backups\eve 2026.zip.") && !said.Any(line => line.StartsWith("Downloading", StringComparison.Ordinal)) &&
            File.Exists(Path.Combine(backups, "eve 2026.zip")) && File.Exists(Path.Combine(backups, "a copy.zip")),
            "The found archive is named, nothing is downloaded, and the player's files stay where they are.");

        // An unpacked client folder nested in the player's folders is used in place after check-dev-client passes it: no
        // copy, no move, and the folder holding it does not stop the launcher taking the install folder.
        string nested = Path.Combine(root, "nested"), found = Path.Combine(nested, "Games", "EVE", "EVE Online - 3724492");
        PutClient(found);
        InstallWithoutClient(nested);
        var runner = new FakeRunner(_ => Ok);
        said.Clear();
        world = new PlayerWorld(nested, new SyncProgress(said), null, runner, docker) { ClientArchive = archive };
        await world.InstallClient(default);
        Check(world.ClientInstalled && world.Client == found && !Directory.Exists(Path.Combine(nested, "client")) && PlayerAssets.HasClient(found),
            "A nested client folder is used where it is, not copied or moved.");
        Check(runner.Ran.Any(c => c.Arguments.Count > 2 && c.Arguments[1] == "check-dev-client" && c.Arguments[2] == found) &&
            said.Contains(@"Using the EVE client found in Games\EVE\EVE Online - 3724492.") && !said.Any(line => line.StartsWith("Downloading", StringComparison.Ordinal)),
            "Sharper's check-dev-client passes the found folder before it is used, and nothing is downloaded.");
        Check(new PlayerWorld(nested, new Progress<string>(), null, runner, docker).Client == found,
            "The found client folder is recorded for the install folder.");

        // A damaged client folder, one missing a file and one of another build are each named, and nothing is downloaded.
        string damaged = Path.Combine(root, "damaged");
        PutClient(Path.Combine(damaged, "EVE", "changed"));
        PutClient(Path.Combine(damaged, "EVE", "incomplete"));
        File.Delete(Path.Combine(damaged, "EVE", "incomplete", "tq", "bin64", "blue.dll"));
        PutClient(Path.Combine(damaged, "old", "EVE"), build: "2548596");
        InstallWithoutClient(damaged);
        var refusing = new FakeRunner(command => command.Arguments[1] == "check-dev-client"
            ? new(1, @"ResFiles\0a\0abc differs from build 3724492's manifest.") : Ok);
        said.Clear();
        world = new PlayerWorld(damaged, new SyncProgress(said), null, refusing, docker) { ClientArchive = archive };
        string? message = null;
        try { await world.InstallClient(default); }
        catch (InvalidDataException error) { message = error.Message; }
        Check(message != null && message.StartsWith("The EVE client in this folder cannot be used, so nothing was downloaded.", StringComparison.Ordinal) &&
            message.Contains(@"EVE\changed: Sharper's check-dev-client still refuses", StringComparison.Ordinal) &&
            message.Contains(@"ResFiles\0a\0abc differs", StringComparison.Ordinal) &&
            message.Contains(@"EVE\incomplete is missing tq\bin64\blue.dll.", StringComparison.Ordinal) &&
            message.Contains(@"old\EVE is not EVE build 3724492 (its tq\start.ini names build 2548596).", StringComparison.Ordinal),
            "A damaged client, one missing a file and one of another build are named in one message, not downloaded over: " + message);
        Check(!world.ClientInstalled && !File.Exists(Path.Combine(damaged, ClientFinder.RecordFile)) && !Directory.Exists(Path.Combine(damaged, "downloads")) &&
            !said.Any(line => line.StartsWith("Downloading", StringComparison.Ordinal)),
            "No download starts and no client is recorded for a damaged one.");
    }
}
