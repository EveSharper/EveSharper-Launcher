using System.IO.Compression;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using EveSharper.Launcher;

internal static partial class HostingChecks
{
    // A player's install folder holding the launcher and a Sharper source zip (GitHub's Download ZIP): Install finds the
    // zip, checks it is Sharper's, unpacks it only inside the install, records the commit GitHub wrote in it and builds
    // from it with no download; a second zip, a zip that is not Sharper's, one with a path that leaves its folder or a link,
    // and any other file are refused with a reason that names them; a newer zip put in the folder later is offered as an
    // update and changes nothing until the player accepts it.
    [SupportedOSPlatform("windows")]
    static async Task SourceZip(string root)
    {
        const string commit = "c1451a4e71ae205fd531b46db6770cdf9eacebcd", newerCommit = "d2f6a1b9e0c4d8a7b3f5e1c9a2d4b6f8e0a1c3d5";
        var made = new DateTimeOffset(2026, 12, 17, 7, 40, 58, TimeSpan.Zero);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string Put(string folder, string name, byte[] bytes)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        byte[] Sharper(string? comment, DateTimeOffset time, params (string Name, string Content, int Mode)[] extra) =>
            GitHubZip("EveSharper-main", comment, time, [.. Tree.Select(f => (f, f, 0)), .. extra]);

        // The folder the owner made: the launcher and EveSharper-main.zip, nothing else.
        string install = Folder("install"), tools = Path.Combine(install, NativeTools.Folder), fetched = Path.Combine(install, SharperSource.FetchedFolder);
        File.WriteAllText(Path.Combine(install, LauncherFeed.LauncherFile), "launcher");
        string zip = Put(install, "EveSharper-main.zip", Sharper(commit, made, ("VERSION-1", "", 0)));
        PlayerWorld.InspectFolder(install);
        var nowhere = new Archives(_ => throw new Exception("A source zip install downloads nothing."));
        var runner = new FakeRunner(command =>
        {
            if (command.Arguments.FirstOrDefault() != "publish") return Ok;
            string tree = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(command.Arguments[1])!, "..", ".."));
            string to = command.Arguments[command.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(to);
            File.WriteAllText(Path.Combine(to, "EveSharper.Tools.dll"), Path.GetFileName(Directory.GetFiles(tree, "VERSION-*").Single()));
            return Ok;
        });
        string support = Put(Folder("support"), "player-support.zip", ModeZip(("dotnet/dotnet.exe", "runtime", 0)));
        var world = new PlayerWorld(install, new Progress<string>(), support, runner, Engine(runner)) { SdkArchive = FakeSdk(install), Http = new HttpClient(nowhere) };
        bool Runs(string path, string version) => world.Source.Zip == path && File.Exists(Path.Combine(fetched, version)) &&
            SharperSource.BuiltFrom(fetched) == world.Source.Identity && SharperSource.BuiltFrom(tools) == world.Source.Identity &&
            File.ReadAllText(Path.Combine(tools, "EveSharper.Tools.dll")) == version &&
            !Directory.Exists(Path.Combine(install, PlayerWorld.UpdateFolder)) && !Directory.GetDirectories(install).Any(d => d.Contains(".old-", StringComparison.Ordinal));
        Check(world.Source.IsMain && world.Shown.Describe == "Sharper from your source zip EveSharper-main.zip (commit c1451a4e71ae from 2026-12-17)",
            "Before anything is installed, source show, world status and Settings name the Sharper zip in the folder, which the install builds.");
        await world.BuildTools(default);
        Check(Runs(zip, "VERSION-1") && nowhere.Requested.Count == 0 && File.Exists(zip),
            "A new install folder holding the launcher and a Sharper source zip builds the tools from that zip, with no download, and keeps the zip.");
        var source = world.Source;
        Check(source.ZipCommit == commit && source.Describe == "Sharper from your source zip EveSharper-main.zip (commit c1451a4e71ae from 2026-12-17)" &&
            !source.Describe.Contains("unreviewed", StringComparison.OrdinalIgnoreCase) && !source.Describe.Contains("not Sharper's main", StringComparison.Ordinal) &&
            source.Identity.Contains(commit, StringComparison.Ordinal) && world.InstalledSharper == null,
            "The install records the commit GitHub wrote as the zip's comment and names the zip as the player's own source.");
        var bare = SharperZip.Read(Put(Folder("bare"), "EveSharper-v1.0.zip", Sharper(null, made)));
        Check(bare.Commit == null && SharperSource.FromZip(bare).Describe == "Sharper from your source zip EveSharper-v1.0.zip (made 2026-12-17)" &&
            SharperZip.Read(Put(Folder("other-comment"), "EveSharper-main.zip", Sharper("not a commit", made))).Commit == null,
            "A zip whose comment names no commit installs, named by its file and date.");

        // Refused zips name the reason, and nothing is unpacked or built from them.
        async Task Refused(string name, string reason, params (string Name, byte[] Bytes)[] files)
        {
            string folder = Folder(name);
            foreach (var (file, bytes) in files) Put(folder, file, bytes);
            await Throws<Exception>(() => Task.Run(() => PlayerWorld.InspectFolder(folder)), $"Opening a folder with {name} says {reason}.", reason);
            var refused = new PlayerWorld(folder, new Progress<string>(), support, runner, Engine(runner)) { SdkArchive = FakeSdk(folder), Http = new HttpClient(nowhere) };
            await Throws<Exception>(() => refused.BuildTools(default), $"Install from a folder with {name} says {reason}.", reason);
            Check(!Directory.Exists(Path.Combine(folder, SharperSource.FetchedFolder)) && !Directory.Exists(Path.Combine(folder, NativeTools.Folder)) &&
                !File.Exists(Path.Combine(root, "escaped.txt")) && !File.Exists(Path.Combine(folder, "escaped.txt")) && nowhere.Requested.Count == 0,
                $"A folder with {name} unpacks and builds nothing.");
        }
        await Refused("an escaping path", "EveSharper-main/../escaped.txt, which would unpack outside its folder",
            ("EveSharper-main.zip", Sharper(commit, made, ("../escaped.txt", "outside", 0))));
        await Refused("a link", "holds a link (EveSharper-main/Dockerfile.link)",
            ("EveSharper-main.zip", Sharper(commit, made, ("Dockerfile.link", "../../escaped.txt", 0xA1FF))));
        await Refused("a zip that is not Sharper", "notes.zip is not Sharper's source: it has no compose.yaml",
            ("notes.zip", GitHubZip("notes", null, made, [("readme.txt", "hello", 0)])));
        await Refused("Sharper without its tools", "it has no src/EveSharper.Tools/EveSharper.Tools.csproj",
            ("EveSharper-main.zip", GitHubZip("EveSharper-main", commit, made, [.. Tree.SkipLast(1).Select(f => (f, f, 0))])));
        await Refused("a file that is not a zip", "broken.zip is not a zip the launcher can read", ("broken.zip", "not a zip"u8.ToArray()));
        await Refused("two zips", "more than one zip (EveSharper-main (1).zip, EveSharper-main.zip)",
            ("EveSharper-main.zip", Sharper(commit, made)), ("EveSharper-main (1).zip", Sharper(newerCommit, made.AddDays(1))));
        await Refused("other files", "holds files the launcher does not use: notes.txt, saves",
            ("EveSharper-main.zip", Sharper(commit, made)), ("notes.txt", "x"u8.ToArray()), ("saves/game.dat", []));
        string escapeTarget = Path.Combine(Folder("extract"), "x");
        await Throws<InvalidDataException>(() => Task.Run(() => SharperZip.Extract(Put(root, "escape.zip", Sharper(commit, made, ("../../escaped.txt", "outside", 0))), escapeTarget)),
            "Unpacking a zip with a path that leaves its folder is refused.", "would unpack outside");
        Check(!Directory.Exists(escapeTarget) && !File.Exists(Path.Combine(root, "escaped.txt")), "A zip with a path that leaves its folder unpacks nothing.");

        // A newer zip put in the folder is offered; nothing changes until the player accepts it.
        Check(await world.CheckSharperUpdate(default) == null, "No update is offered while the folder holds only the zip it was built from.");
        string older = Put(install, "EveSharper-old.zip", Sharper(newerCommit, made.AddDays(-3), ("VERSION-0", "", 0)));
        Check(await world.CheckSharperUpdate(default) == null, "An older zip put in the folder is not offered.");
        File.Delete(older);
        string newer = Put(install, "EveSharper-main (1).zip", Sharper(newerCommit, made.AddDays(1), ("VERSION-2", "", 0)));
        var update = await world.CheckSharperUpdate(default);
        Check(update is { Newest: null, Zip: { } offered } && offered.File == newer && offered.Commit == newerCommit &&
            update.Installed == source.Describe && update.Offered.Contains("commit d2f6a1b9e0c4 from 2026-12-18", StringComparison.Ordinal),
            "A newer zip put in the folder is offered as an update naming the installed and the offered commit.");
        await world.FetchSource(default);
        await world.BuildTools(default);
        Check(Runs(zip, "VERSION-1"), "An offered zip changes nothing until the player accepts it: the source and tools stay at the installed zip.");
        await world.UpdateSharper(update!, default);
        Check(Runs(newer, "VERSION-2") && world.Source.ZipCommit == newerCommit, "An accepted zip update rebuilds the tools from the newer zip and records it.");
        Check(await world.CheckSharperUpdate(default) == null, "After the update neither zip is offered: the one it runs and the older one.");

        // A zip changed in place is refused until it is accepted as an update.
        File.WriteAllBytes(newer, Sharper(newerCommit, made.AddDays(2), ("VERSION-3", "", 0)));
        await Throws<InvalidDataException>(() => world.FetchSource(default), "A rebuild from a zip changed since install is refused.", "has changed since");
        Check(Runs(newer, "VERSION-2"), "A refused rebuild keeps the installed source and tools.");
    }

    // A zip as GitHub's Download ZIP makes it: every file under one top folder, dated at the commit, the commit as its comment.
    static byte[] GitHubZip(string top, string? comment, DateTimeOffset time, (string Name, string Content, int Mode)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry(top + "/").LastWriteTime = time;
            foreach (var (name, content, mode) in files)
            {
                var entry = zip.CreateEntry($"{top}/{name}");
                entry.LastWriteTime = time;
                entry.ExternalAttributes = mode << 16;
                using var open = entry.Open();
                open.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        var bytes = stream.ToArray();
        if (comment == null) return bytes;
        // The end record closes the zip with its comment's length, then the comment.
        var text = Encoding.UTF8.GetBytes(comment);
        bytes[^2] = (byte)text.Length;
        bytes[^1] = (byte)(text.Length >> 8);
        return [.. bytes, .. text];
    }
}
