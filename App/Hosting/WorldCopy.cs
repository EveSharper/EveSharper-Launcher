using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// What a world copy holds besides its dump: when it was taken, the Sharper the world ran then (its source, and for
// Sharper's main its commit), that Sharper named for the player, and the dump's SHA-256.
internal sealed record WorldCopyRecord(DateTimeOffset Time, SharperSource SharperSource, SharperCommit? Commit, string Description, string Sha256);

// The copy of a hosted world's database an accepted Sharper update takes before it replaces anything, because Sharper
// brings a database forward when it opens it and an older Sharper refuses a newer one. The copy is a pg_dump of the
// world's database (named on line 2 of world/player.store) into a staging folder in the world, swapped into
// world/before-update only once it is whole, so only the latest whole copy is kept. Restore puts it back into a new
// database, points player.store at it and only then drops the database it replaces. Every database command runs in a
// one-off container of the image Sharper's compose.yaml runs the database from, on the world's Compose network (its
// project from sharper.env), with the password only through the environment, as the old-world move does.
internal sealed class WorldCopy(ICommandRunner commands, string docker, ComposeStack stack, SharperEnv env, IProgress<string> progress)
{
    internal const string Folder = "before-update", DumpFile = "world.dump", RecordFile = "copy.json";
    const string Staging = Folder + ".new-", User = "evesharper", Mounted = "/copy", DumpInContainer = Mounted + "/" + DumpFile;
    static readonly Regex DatabaseName = new(@"^es_[A-Za-z0-9]{1,60}\z");

    internal static string In(string world) => Path.Combine(world, Folder);

    // The last whole copy in a world folder; null before one was taken.
    internal static WorldCopyRecord? Read(string world)
    {
        string path = Path.Combine(In(world), RecordFile);
        if (!File.Exists(path)) return null;
        var copy = JsonSerializer.Deserialize<WorldCopyRecord>(File.ReadAllBytes(path));
        if (copy?.SharperSource is null || copy.Description is null || copy.Sha256 is null) throw new InvalidDataException($"Unreadable {path}.");
        copy.SharperSource.Validate();
        return copy;
    }

    // The world's database, named on line 2 of its player.store; null when the world has no store yet.
    internal static string? Database(string world)
    {
        string store = Path.Combine(world, "player.store");
        if (!File.Exists(store)) return null;
        string[] lines = File.ReadAllLines(store);
        return lines.Length > 1 && DatabaseName.IsMatch(lines[1].Trim()) ? lines[1].Trim()
            : throw new InvalidDataException($"{store} does not name a database Sharper can open.");
    }

    // A one-off container of the database image on the world's network, mounting folder at /copy.
    Command Postgres(string? folder, bool readOnly, params string[] arguments)
    {
        string[] mount = folder != null ? ["--mount", $"type=bind,source={folder},target={Mounted}" + (readOnly ? ",readonly" : "")] : [];
        return new(docker, ["run", "--rm", "--pull", "never", "--network", ComposeStack.Network(env), "-e", "PGPASSWORD", .. mount,
            stack.DatabaseImage(), .. arguments])
        { Environment = new Dictionary<string, string?> { ["PGPASSWORD"] = SharperEnv.DatabasePassword(stack.World) } };
    }

    internal Command Dump(string folder, string database) => Postgres(folder, false,
        "pg_dump", "-h", "db", "-U", User, "-d", database, "-Fc", "-f", DumpInContainer);
    internal Command Sql(params string[] statements) => Postgres(null, false,
        ["psql", "-h", "db", "-U", User, "-d", "postgres", "-v", "ON_ERROR_STOP=1", .. statements.SelectMany(sql => new[] { "-c", sql })]);
    internal Command Restore(string database) => Postgres(In(stack.World), true,
        "pg_restore", "-h", "db", "-U", User, "-d", database, "--no-owner", "--no-acl", "--exit-on-error", "--single-transaction", DumpInContainer);

    static string Sha256Of(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // Dumps the world's database into a new staging folder, then puts it in place of the last copy. The world's database
    // must be running. A copy that fails leaves the last copy as it was.
    internal async Task<WorldCopyRecord> Take(string database, SharperSource source, SharperCommit? commit, string description, CancellationToken token)
    {
        if (!DatabaseName.IsMatch(database)) throw new InvalidDataException($"The world's player.store names {database}, not a database Sharper can open.");
        // A staging folder an earlier copy left when it was stopped goes first; only folders of the copy's own naming.
        foreach (string left in Directory.EnumerateDirectories(stack.World, Staging + "*")) Directory.Delete(left, true);
        string staging = Path.Combine(stack.World, Staging + Guid.NewGuid().ToString("N"));
        try
        {
            // The dump holds the whole world, passwords included: only this user can open the folder it is written to.
            PrivateAccess.Folder(staging);
            progress.Report("Copying the world's database…");
            await commands.Checked(Dump(staging, database), "Copying the world's database (pg_dump)", token);
            string dump = Path.Combine(staging, DumpFile);
            if (!File.Exists(dump) || new FileInfo(dump).Length == 0) throw new IOException("pg_dump wrote no copy of the world's database.");
            var copy = new WorldCopyRecord(DateTimeOffset.Now, source, commit, description, await Task.Run(() => Sha256Of(dump), token));
            File.WriteAllBytes(Path.Combine(staging, RecordFile), JsonSerializer.SerializeToUtf8Bytes(copy));
            PlayerWorld.ReplaceFolders((staging, In(stack.World)));
            progress.Report("Copied the world's database.");
            return copy;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    // Restores the copy into a new database of the world, points player.store at it, then drops the database it held
    // before. The world's database must be running. A restore that fails before player.store names the new database
    // drops the new one and leaves the world as it was. Returns the new database's name.
    internal async Task<string> Put(WorldCopyRecord copy, CancellationToken token)
    {
        string old = Database(stack.World) ?? throw new InvalidOperationException("The world has no player.store naming its database, so there is nothing to restore into.");
        string dump = Path.Combine(In(stack.World), DumpFile);
        if (!File.Exists(dump) || await Task.Run(() => Sha256Of(dump), token) != copy.Sha256)
            throw new InvalidDataException($"The world copy in {In(stack.World)} is not the one taken ({DumpFile} is missing or changed), so nothing was restored.");
        string fresh = "es_" + Guid.NewGuid().ToString("N");
        progress.Report("Restoring the world copy into a new database…");
        await commands.Checked(Sql($"CREATE DATABASE {fresh}"), "Creating the restored world's database", token);
        try
        {
            await commands.Checked(Restore(fresh), "Restoring the world copy (pg_restore)", token);
            await commands.Checked(Sql($"COMMENT ON DATABASE {fresh} IS '{ComposeStack.StoreInContainer}'"), "Naming the restored world's database", token);
            string store = Path.Combine(stack.World, "player.store");
            string[] lines = File.ReadAllLines(store);
            PlayerAssets.ReplaceClientFile(store, new UTF8Encoding(false).GetBytes(string.Join("\n", lines.Select((line, at) => at == 1 ? fresh : line)) + "\n"));
        }
        catch
        {
            var dropped = await commands.Run(Sql($"DROP DATABASE IF EXISTS {fresh} WITH (FORCE)"), CancellationToken.None);
            if (dropped.ExitCode != 0) progress.Report($"The partly restored database {fresh} could not be removed. {dropped.Explained}".Trim());
            throw;
        }
        var removed = await commands.Run(Sql($"DROP DATABASE IF EXISTS {old} WITH (FORCE)"), CancellationToken.None);
        if (removed.ExitCode != 0) progress.Report($"The world now runs the restored copy, but its database from before ({old}) could not be removed. {removed.Explained}".Trim());
        return fresh;
    }
}
