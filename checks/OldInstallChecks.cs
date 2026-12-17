using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;

// Installs the released launcher (main at 5dbe087) made are converted on the first start of this launcher: every field
// the player sees is kept, a conversion that cannot finish changes nothing, a second start converts nothing, and only
// the old launcher's own container loses its grants on the client.
[SupportedOSPlatform("windows")]
internal static class OldInstallChecks
{
    static void Check(bool ok, string purpose) { if (!ok) throw new Exception(purpose); }

    // login.dat as the released launcher wrote it: its Keys record, serialized and protected for this Windows user.
    sealed record Keys(string Db, string Game, int Port);
    internal const string Game = "Es1!0123456789abcdef01234567", Database = "es_c17c3e53bff0458e85466f9aeac2c431";

    static byte[] Protect(byte[] bytes) => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
    static string Reveal(string path) => Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));

    // The folder the released launcher leaves after Install with portable PostgreSQL, laid out file by file as its code
    // writes them. ownerIdentity: account-setup-v2 (the owner identity and per-account passwords); accountList: the
    // roster it saved with a second account and that account's saved password.
    internal static string OldWorld(string root, bool ownerIdentity, bool accountList)
    {
        void Write(string name, byte[] bytes)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        void Text(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));
        Text(SetupRemoval.MarkerFile, OldInstall.Format);
        Write("login.dat", Protect(JsonSerializer.SerializeToUtf8Bytes(new Keys(Convert.ToHexString(new byte[24]), Game, 56800))));
        Text("player.store", $"EveSharper PostgreSQL store\n{Database}\ncode-first\n");
        Text("pgdata/PG_VERSION", "17\n");
        Write("pgdata/base/5/16384", [1, 2, 3, 4]);
        Text("postgres.log", "database system is shut down\n");
        Text("ready-0.1.3", "3724492");
        Text("client-installed", "3724492");
        Text("server-installed", "3724492");
        Write("cache/0.1.3/static.evescache", [9, 8, 7]);
        Text("share-address.txt", "192.168.1.20");
        Text("archive-folder.txt", "D:\\");
        Write("world.lock", []);
        Text("_local/certs/evesharper-ca-cert.pem", "ca");
        Directory.CreateDirectory(Path.Combine(root, "relay", "AB5433051EE615A0"));
        Write("support-v1/dotnet/dotnet.exe", []);
        Write("support-v1/postgres/bin/pg_ctl.exe", []);
        foreach (var file in new[] { "tq/start.ini", "tq/bin64/exefile.exe", "tq/bin64/blue.dll", "tq/bin64/cacert.pem", "tq/bin64/launchdarkly_stackless_client_sdk.pyd",
            "tq/bin64/packages/certifi/cacert.pem", "tq/code.ccp", "index_tranquility.txt", "ResFiles/0a/0abc", "tq/settings_EveSharperLocal/core_user_1.dat" })
            Text(Path.Combine("client", file), file == "tq/start.ini" ? "[main]\nbuild = 3724492\n" : "client");
        if (ownerIdentity) Text("account-setup-v2", "1");
        if (accountList)
        {
            Write("local-accounts.json", JsonSerializer.SerializeToUtf8Bytes(new[] { "pilot", "station-supply" }));
            Write(Path.GetRelativePath(root, PlayerWorld.PasswordFile(root, "station-supply")), Protect(Encoding.UTF8.GetBytes("Station-1!")));
        }
        return root;
    }

    internal static Dictionary<string, byte[]> Files(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    static bool Same(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, params string[] changed) =>
        before.Keys.Where(k => !changed.Contains(k)).All(k => after.TryGetValue(k, out var bytes) && bytes.AsSpan().SequenceEqual(before[k]));

    static bool Unchanged(Dictionary<string, byte[]> before, string root)
    {
        var after = Files(root);
        return after.Count == before.Count && Same(before, after);
    }

    static void Refused(Action action, string purpose, string containing)
    {
        try { action(); }
        catch (Exception error) when (error.Message.Contains(containing, StringComparison.Ordinal)) { return; }
        throw new Exception(purpose);
    }

    internal static void Run(string testRoot)
    {
        Keeps(Path.Combine(testRoot, "old-roster"));
        KeepsOwner(Path.Combine(testRoot, "old-owner"));
        FailureChangesNothing(Path.Combine(testRoot, "old-failing"));
        Grants(Path.Combine(testRoot, "old-grants"));
    }

    // A world from before the owner identity, with its saved roster: everything the player saw is there afterwards.
    static void Keeps(string root)
    {
        OldWorld(root, ownerIdentity: false, accountList: true);
        PlayerWorld.InspectFolder(root);
        var before = Files(root);
        var lines = new List<string>();
        var world = new PlayerWorld(root, new SyncProgress(lines));
        Check(!world.ClientInstalled, "Fixture: the old install is not yet this launcher's.");

        Check(world.AdoptOldInstall(), "The first start converts an install the released launcher made.");
        Check(SetupRemoval.Claimed(root) && !SetupRemoval.Marked(root) && OldInstall.Is(root),
            "The converted folder is this launcher's and keeps the released launcher's marker, so the released launcher still opens it.");
        var after = Files(root);
        Check(Same(before, after), "Every file of the old install is kept byte for byte: marker, database, logins, caches, client, settings.");
        Check(world.KnownAccounts.SequenceEqual(["pilot", "station-supply"]), "The account list is kept.");
        Check(world.HasPassword("station-supply") && world.RevealPassword("station-supply") == "Station-1!", "A saved account password still reveals.");
        Check(world.HasPassword("pilot") && world.RevealPassword("pilot") == Game, "The first pilot's password from login.dat is saved where this launcher reads it.");
        Check(world.Client == Path.Combine(root, "client") && world.ClientInstalled, "The client stays where it is and counts as installed.");
        Check(world.Root == Path.GetFullPath(root), "The install keeps its folder and name.");
        Check(!File.Exists(Path.Combine(root, "owner.dat")), "A world from before the owner identity gets no owner password.");
        var record = OldInstall.Read(root) ?? throw new Exception("The old world is recorded.");
        Check(record.Format == OldInstall.Format && record.Database == new OldInstall.KeptDatabase("portable", Database, 56800) &&
            record.Accounts.SequenceEqual(["pilot", "station-supply"]), "The record names the kept database, its port and the accounts.");
        Check(after.Keys.Except(before.Keys, StringComparer.OrdinalIgnoreCase).Order().SequenceEqual(new[] {
            OldInstall.RecordFile, Path.GetRelativePath(root, PlayerWorld.PasswordFile(root, "pilot")) }.Order(), StringComparer.OrdinalIgnoreCase),
            "The conversion adds only the record and the first pilot's password; the container release follows start-client's revoke.");
        Check(lines.Any(line => line.StartsWith("Converted this install", StringComparison.Ordinal)), "The conversion is reported.");

        // A second start converts nothing.
        var converted = Files(root);
        Check(!world.AdoptOldInstall() && !new PlayerWorld(root, new Progress<string>()).AdoptOldInstall(), "A second start converts nothing.");
        PlayerWorld.InspectFolder(root);
        PlayerWorld.Claim(root);
        Check(Unchanged(converted, root), "A second start and a later claim change no file.");

        // Only a change the released launcher could not follow (a removal, or the world moved and ready) marks the folder
        // as this launcher's alone; the released launcher then refuses it rather than host a copy that diverged.
        OldInstall.Commit(root);
        Check(SetupRemoval.Marked(root) && !OldInstall.Is(root) && !OldInstall.Converted(root) && world.ClientInstalled && !world.AdoptOldInstall(),
            "A committed folder is this launcher's alone and converts nothing again.");
        OldInstall.Commit(root);
        Check(SetupRemoval.Marked(root), "Committing again changes nothing.");
    }

    // A world with the owner identity and no saved roster: the owner keeps its password and the first account shows.
    static void KeepsOwner(string root)
    {
        OldWorld(root, ownerIdentity: true, accountList: false);
        var before = Files(root);
        PlayerWorld.Claim(root);
        Check(SetupRemoval.Claimed(root) && OldInstall.Is(root) && Same(before, Files(root)), "Claiming an old install converts it and keeps its files, its marker too.");
        var world = new PlayerWorld(root, new Progress<string>());
        Check(Reveal(Path.Combine(root, "owner.dat")) == Game, "The world owner's identity keeps its password.");
        Check(world.KnownAccounts.SequenceEqual(["pilot"]), "A ready world without a saved roster still shows its first account.");
        Check(!world.HasPassword("pilot"), "Accounts after the owner identity keep only the passwords that were saved.");

        // A removal changes what the released launcher uses, so it marks the folder as this launcher's alone first.
        SetupRemoval.Remove(root, SetupRemoval.Parts.Client);
        Check(SetupRemoval.Marked(root) && !OldInstall.Is(root) && SetupRemoval.Removed(root, false), "A removal in a converted folder makes it this launcher's alone.");
    }

    // Conversions that cannot finish leave every old record as it was and say why.
    static void FailureChangesNothing(string root)
    {
        // Logins another Windows user protected (here: unreadable bytes) cannot be carried over.
        string unreadable = OldWorld(Path.Combine(root, "logins"), ownerIdentity: false, accountList: true);
        File.WriteAllBytes(Path.Combine(unreadable, "login.dat"), [1, 2, 3]);
        var before = Files(unreadable);
        Refused(() => PlayerWorld.InspectFolder(unreadable), "Opening the folder names why it cannot be converted.", "login.dat");
        Refused(() => new PlayerWorld(unreadable, new Progress<string>()).AdoptOldInstall(), "The failed conversion says why.", "files are unchanged");
        Refused(() => PlayerWorld.Claim(unreadable), "Claiming refuses the same way.", "login.dat");
        Check(Unchanged(before, unreadable) && !File.Exists(Path.Combine(unreadable, OldClientContainer.DoneFile)),
            "A conversion refused before writing changes nothing, container release included.");

        // A write that fails after others succeeded: those are taken back.
        string blocked = OldWorld(Path.Combine(root, "blocked"), ownerIdentity: false, accountList: false);
        File.WriteAllText(Path.Combine(blocked, "account-passwords"), "not a folder");
        before = Files(blocked);
        Refused(() => new PlayerWorld(blocked, new Progress<string>()).AdoptOldInstall(), "The failed conversion says why.", "files are unchanged");
        Check(Unchanged(before, blocked) && OldInstall.Is(blocked), "A conversion that fails midway takes back what it wrote; the old records stay.");

        // A database without its connection details is kept and refused, as the released launcher did.
        string lost = OldWorld(Path.Combine(root, "lost"), ownerIdentity: false, accountList: true);
        File.Delete(Path.Combine(lost, "login.dat"));
        before = Files(lost);
        Refused(() => new PlayerWorld(lost, new Progress<string>()).AdoptOldInstall(), "A database without login.dat is refused.", "Restore login.dat");
        Check(Unchanged(before, lost), "A refused database is kept unchanged.");
    }

    // Only the container whose SID derives from this install folder's name loses its grants; others keep theirs.
    static void Grants(string root)
    {
        OldWorld(root, ownerIdentity: false, accountList: true);
        string client = Path.Combine(root, "client"), exe = Path.Combine(client, "tq", "bin64", "exefile.exe");
        var old = OldClientContainer.SidFor(root);
        var other = OldClientContainer.SidFor(Path.Combine(root, "another-install"));
        Check(old.Value.StartsWith("S-1-15-2-", StringComparison.Ordinal) && !old.Equals(other), "Fixture: AppContainer SIDs derive from the folder name.");
        bool Has(string path, SecurityIdentifier sid) => new DirectoryInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(sid));
        bool HasFile(string path, SecurityIdentifier sid) => new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(sid));
        var folder = new DirectoryInfo(client);
        var acl = folder.GetAccessControl();
        foreach (var sid in new[] { old, other })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(acl);
        Check(Has(client, old) && HasFile(exe, old) && Has(client, other), "Fixture: both containers hold the client folder.");

        // start-client's kept grant recorded the client folder's access list with the old container's entry in it; until
        // start-client --revoke takes that grant back, releasing the old entries would only have them written back.
        string state = Directory.CreateDirectory(Path.Combine(root + "-start-client")).FullName, kept = OldClientContainer.StartClientState;
        OldClientContainer.StartClientState = state;
        try
        {
            string record = OldClientContainer.StartClientRecord(client);
            File.WriteAllText(record, "kept\t...");
            var revokes = new List<bool>();
            var runner = new HostingChecks.FakeRunner(command =>
            {
                if (command.Arguments.Contains("--revoke")) { revokes.Add(Has(client, old)); File.Delete(record); }
                return new(0, "Took back the read permission start-client kept for the client's AppContainer.");
            });
            var world = new PlayerWorld(root, new Progress<string>(), null, runner);
            Check(world.AdoptOldInstall(), "The old install is converted.");
            Check(Has(client, old) && !File.Exists(Path.Combine(root, OldClientContainer.DoneFile)), "The conversion leaves the old grants to the release.");
            world.ReleaseOldContainer().GetAwaiter().GetResult();
            Check(Has(client, old) && runner.Ran.Count == 0, "Without Sharper's tools to revoke start-client's kept grant first, the release waits.");

            // The launcher's own runtime and the tools built; the old launcher's runtime in support-v1 stays as it was.
            string runtime = Path.Combine(root, PlayerWorld.RuntimeFolder, "dotnet", "dotnet.exe");
            foreach (var file in new[] { runtime, Path.Combine(root, NativeTools.Folder, "EveSharper.Tools.dll") })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "");
            }
            world.ReleaseOldContainer().GetAwaiter().GetResult();
            Check(Has(client, old) && runner.Ran.Count == 0, "While the released launcher still uses the folder, its container keeps its grants.");
            OldInstall.Commit(root);
            world.ReleaseOldContainer().GetAwaiter().GetResult();
            Check(revokes.SequenceEqual([true]) && runner.Ran.Single().Arguments.Skip(1).SequenceEqual(["start-client", client, "--revoke"]),
                "start-client --revoke runs once, while the old grants are still there, before they are taken back.");
            Check(runner.Ran.All(command => command.File == runtime), "Sharper's tools run on this launcher's own runtime, never the old install's support-v1.");
            Check(!Has(client, old) && !HasFile(exe, old), "The old launcher's container loses its grants on the client, inherited ones included.");
            Check(Has(client, other) && HasFile(exe, other), "Another container's grant on the client stays.");
            Check(File.ReadAllText(Path.Combine(root, OldClientContainer.DoneFile)) == OldClientContainer.NameFor(root), "The release is recorded with the old container's name.");
            Check(File.Exists(Path.Combine(root, OldInstall.SupportFolder, "dotnet", "dotnet.exe")), "The old runtime stays where it is.");
        }
        finally { OldClientContainer.StartClientState = kept; }
    }

    sealed class SyncProgress(List<string> lines) : IProgress<string>
    {
        public void Report(string value) { lock (lines) lines.Add(value); }
    }
}
