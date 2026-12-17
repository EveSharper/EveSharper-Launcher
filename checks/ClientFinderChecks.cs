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

    // A client folder the player already has outside the install folder (their own EVE install) is used where it is once
    // check-dev-client passes it, recorded by its full path, and only forgotten on removal; a link, a folder holding the
    // install folder and a client Sharper refuses are not used, and a chosen client that is gone is never downloaded over.
    [SupportedOSPlatform("windows")]
    static async Task ChosenClient(string root)
    {
        var docker = Engine(new FakeRunner(DockerReplies()));
        var archive = Pinned(ClientZip());
        string install = Path.Combine(root, "install"), own = Path.Combine(root, "My Games", "EVE Online - 3724492");
        PutClient(own);
        InstallWithoutClient(install);
        var runner = new FakeRunner(_ => Ok);
        var said = new List<string>();
        var world = new PlayerWorld(install, new SyncProgress(said), null, runner, docker) { ClientArchive = archive };
        await world.UseClient(own + Path.DirectorySeparatorChar, default);
        Check(world.ClientInstalled && world.Client == own && File.ReadAllText(Path.Combine(install, ClientFinder.RecordFile)) == own &&
            !Directory.Exists(Path.Combine(install, "client")) && PlayerAssets.HasClient(own),
            "A client folder outside the install folder is used where it is and recorded by its full path.");
        Check(runner.Ran.Any(c => c.Arguments.Count > 2 && c.Arguments[1] == "check-dev-client" && c.Arguments[2] == own) && said.Contains($"Using the EVE client in {own}."),
            "Sharper's check-dev-client passes the chosen folder before it is used.");
        Check(new PlayerWorld(install, new Progress<string>(), null, runner, docker).Client == own, "The chosen client is read back for the install folder.");

        // Links are refused as start-client refuses them: the chosen folder itself, and a link inside it on the way to tq.
        string link = Path.Combine(root, "linked EVE"), inner = Path.Combine(root, "inner link");
        Junction(link, own);
        PutClient(inner);
        Directory.Delete(Path.Combine(inner, "tq"), true);
        Junction(Path.Combine(inner, "tq"), Path.Combine(own, "tq"));
        try
        {
            await Throws<InvalidDataException>(() => world.UseClient(link, default), "A chosen folder that is a junction is refused.", "is a link");
            await Throws<InvalidDataException>(() => world.UseClient(inner, default), "A chosen folder with a junction inside it is refused.", "linked path");
            await Throws<InvalidDataException>(() => world.UseClient(root, default), "A folder holding the install folder is refused.", "holds this install folder");
            var refusing = new FakeRunner(command => command.Arguments[1] == "check-dev-client" ? new(1, @"tq\code.ccp differs from build 3724492's manifest.") : Ok);
            string other = Path.Combine(root, "Other EVE");
            PutClient(other);
            await Throws<InvalidDataException>(() => new PlayerWorld(install, new Progress<string>(), null, refusing, docker) { ClientArchive = archive }.UseClient(other, default),
                "A client Sharper's check-dev-client refuses is not used.", "still refuses this EVE client after restore-client");
            Check(File.ReadAllText(Path.Combine(install, ClientFinder.RecordFile)) == own, "Refused choices leave the recorded client as it was.");

            // A chosen client that is gone: nothing is downloaded or unpacked in its place.
            Directory.Move(own, own + " moved");
            said.Clear();
            world = new PlayerWorld(install, new SyncProgress(said), null, runner, docker) { ClientArchive = archive };
            await Throws<InvalidDataException>(() => world.InstallClient(default), "A chosen client that is gone is named.", "The EVE client you chose");
            Check(!Directory.Exists(own) && !Directory.Exists(Path.Combine(install, "client")) && !Directory.Exists(Path.Combine(install, "downloads")),
                "Nothing is downloaded or unpacked in place of a chosen client that is gone.");
            Directory.Move(own + " moved", own);

            // Removing the client forgets the chosen folder and keeps every one of its files.
            var before = Directory.GetFiles(own, "*", SearchOption.AllDirectories).Order().ToArray();
            string result = await world.Remove(SetupRemoval.Parts.Client, default);
            Check(Directory.GetFiles(own, "*", SearchOption.AllDirectories).Order().SequenceEqual(before) && !File.Exists(Path.Combine(install, ClientFinder.RecordFile)) &&
                !world.ClientInstalled && result.Contains($"Your EVE client in {own} was kept", StringComparison.Ordinal),
                "Removing a chosen client only forgets it: " + result);
        }
        finally
        {
            // The junctions go first and on their own: a recursive delete of the check's folder does not remove them.
            Unlink(link);
            Unlink(Path.Combine(inner, "tq"));
        }
    }

    static void Unlink(string link)
    {
        if (new DirectoryInfo(link).LinkTarget != null) Directory.Delete(link);
    }

    static void Junction(string link, string target)
    {
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        mklink.StandardOutput.ReadToEnd();
        mklink.WaitForExit();
        Check(mklink.ExitCode == 0 && Directory.Exists(link), "Fixture: a junction is made.");
    }
}
