using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveSharper.Launcher;

// The values world-setup writes to the world's sharper.env that the launcher needs. World: the world folder it was
// written for (SHARPER_WORLD, which Compose mounts as /world), so a copied or moved folder can be told apart.
internal sealed record SharperEnv(string Project, string Mode, string? Bind, string? Connection, string? PlayerPort, string? World = null)
{
    internal static SharperEnv? Read(string world)
    {
        if (Values(world) is not { } values) return null;
        if (!values.TryGetValue("COMPOSE_PROJECT_NAME", out var project) || project.Length == 0 ||
            !values.TryGetValue("SHARPER_MODE", out var mode) || mode is not ("local" or "remote"))
            throw new InvalidDataException("The world's sharper.env is incomplete. Run world setup again.");
        return new(project, mode, values.GetValueOrDefault("SHARPER_BIND"), values.GetValueOrDefault("SHARPER_CONNECTION"),
            values.GetValueOrDefault("SHARPER_PLAYER_PORT"), values.GetValueOrDefault("SHARPER_WORLD"));
    }

    // Sharper's own writer (./sharper setup) single-quotes only these values, and its reader takes the raw text after
    // '=': a quote around any other value becomes part of it, so a quoted COMPOSE_PROJECT_NAME made world-setup refuse
    // the world's own project.
    static readonly string[] Quoted = ["SHARPER_WORLD", "SHARPER_CONNECTION"];
    // The values the launcher rewrites (Rewrite's callers).
    static readonly string[] Rewritten = ["COMPOSE_PROJECT_NAME", "SHARPER_WORLD"];

    // A sharper.env line written exactly as Sharper writes that name.
    internal static string Line(string name, string value) => name + "=" + (Quoted.Contains(name) ? "'" + value + "'" : value);

    // The values the launcher rewrites whose line is not as Sharper writes it (an earlier launcher quoted every value it
    // wrote), with their values, so the rewrite puts them back in Sharper's form.
    internal static Dictionary<string, string> Misformatted(string world)
    {
        string path = Path.Combine(world, "sharper.env");
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return found;
        foreach (var line in File.ReadAllLines(path))
            if (Parse(line) is var (name, value) && Rewritten.Contains(name) && line != Line(name, value)) found[name] = value;
        return found;
    }

    // Sets the named values in the world's sharper.env, keeping every other line as it is.
    internal static void Rewrite(string world, IReadOnlyDictionary<string, string> changes)
    {
        string path = Path.Combine(world, "sharper.env");
        var lines = File.ReadAllLines(path).ToList();
        foreach (var (name, value) in changes)
        {
            string line = Line(name, value);
            int at = lines.FindIndex(l => l.StartsWith(name + "=", StringComparison.Ordinal));
            if (at >= 0) lines[at] = line;
            else lines.Add(line);
        }
        PlayerAssets.ReplaceClientFile(path, Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
    }

    // The world database's password, which only the database containers are given.
    internal static string DatabasePassword(string world) => Values(world)?.GetValueOrDefault("SHARPER_DB_PASSWORD") is { Length: > 0 } password
        ? password : throw new InvalidDataException("The world's sharper.env has no database password. Run world setup again.");

    static Dictionary<string, string>? Values(string world)
    {
        string path = Path.Combine(world, "sharper.env");
        if (!File.Exists(path)) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(path))
            if (Parse(line) is var (name, value)) values[name] = value;
        return values;
    }

    // A line's name and value, without the single quotes Sharper puts around some values; null for a comment.
    static (string Name, string Value)? Parse(string line)
    {
        int equals = line.IndexOf('=');
        if (line.Length == 0 || line[0] == '#' || equals <= 0) return null;
        string value = line[(equals + 1)..];
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') value = value[1..^1];
        return (line[..equals], value);
    }
}

// The world's Compose project as the launcher records it in the world folder (compose-project.json): the name its
// database volume lives under, and the world folder it was made in (empty when that is not known). A new world gets a
// name of its own, never one taken from its path, so a world set up where an earlier install was deleted never meets
// that install's leftover database. The record wins over sharper.env's COMPOSE_PROJECT_NAME.
internal sealed record WorldProject(string Project, string MadeIn)
{
    internal const string FileName = "compose-project.json";

    internal static WorldProject? Read(string world)
    {
        string path = Path.Combine(world, FileName);
        if (!File.Exists(path)) return null;
        WorldProject? record;
        try { record = JsonSerializer.Deserialize<WorldProject>(File.ReadAllBytes(path)); }
        catch (JsonException) { record = null; }
        return record is { Project.Length: > 0, MadeIn: not null } ? record
            : throw new InvalidDataException($"The world's {FileName} is damaged. Restore it, or remove the world's database and set it up again.");
    }

    internal void Write(string world)
    {
        Directory.CreateDirectory(world);
        PlayerAssets.ReplaceClientFile(Path.Combine(world, FileName), JsonSerializer.SerializeToUtf8Bytes(this));
    }

    // The world folder's name and eight random hex digits.
    internal static WorldProject New(string world) =>
        new($"sharper-{ComposeStack.FolderName(world)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}", ComposeStack.FullFolder(world));
}

internal sealed record StackStatus(bool Running, bool Healthy, string Summary);

// Builds the docker compose command lines ./sharper runs, for a world folder and a Sharper source tree. Windows has no
// sh by default, so the launcher runs these itself.
internal sealed class ComposeStack(string docker, string source, string world)
{
    internal const string Image = "evesharper/sharper:local";
    internal const string StoreInContainer = "/world/player.store";
    internal string World => world;
    internal string Source => source;
    string File(string name) => Path.Combine(source, name);
    string EnvFile => Path.Combine(world, "sharper.env");

    // The name launchers before the record gave a world, like ./sharper: the world folder name plus a short hash of its
    // path. A world from before the record that has this name was set up in the folder it is in.
    internal static string ProjectFor(string world)
    {
        string full = FullFolder(world);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant()))).ToLowerInvariant()[..6];
        return $"sharper-{FolderName(full)}-{hash}";
    }

    internal static string FullFolder(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    // A folder's name as a Compose project name may hold it.
    internal static string FolderName(string folder)
    {
        var name = new StringBuilder();
        foreach (char c in Path.GetFileName(FullFolder(folder)).ToLowerInvariant())
            name.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' ? c : '-');
        return name.ToString();
    }

    // Setup runs before sharper.env exists; these only fill compose.yaml's names. SHARPER_UID/GID stay unset so the
    // image's own user (1654) applies, which is right for Docker Desktop's shares.
    IReadOnlyDictionary<string, string?> SetupEnvironment => new Dictionary<string, string?>
    {
        ["SHARPER_WORLD"] = world, ["SHARPER_DB_PASSWORD"] = "setup", ["SHARPER_HOST_WORLD"] = world,
        ["SHARPER_UID"] = null, ["SHARPER_GID"] = null, ["COMPOSE_PROJECT_NAME"] = null
    };

    internal Command SetupBuild(string project) =>
        new(docker, ["compose", "--project-directory", source, "-f", File("compose.yaml"), "-p", project, "build", "sharper"])
        { Environment = SetupEnvironment };

    internal Command WorldSetup(string project, IEnumerable<string> options) =>
        new(docker, ["compose", "--project-directory", source, "-f", File("compose.yaml"), "-p", project, "run", "--rm", "--no-deps",
            "-e", "SHARPER_HOST_WORLD", "sharper", "tools", "world-setup",
            "--project", project, .. options, "--non-interactive"])
        { Environment = SetupEnvironment };

    internal Command Compose(SharperEnv env, params string[] arguments) => ComposeWith(env, [], arguments);

    // A Compose command that also reads the launcher's own files after Sharper's compose.yaml and mode file.
    Command ComposeWith(SharperEnv env, string[] launcherFiles, string[] arguments) =>
        new(docker, ["compose", "--project-directory", source, "--env-file", EnvFile, "-p", env.Project,
            "-f", File("compose.yaml"), "-f", File($"compose.{env.Mode}.yaml"), .. launcherFiles.SelectMany(file => new[] { "-f", file }), .. arguments])
        { Environment = new Dictionary<string, string?> { ["SHARPER_UID"] = null, ["SHARPER_GID"] = null, ["COMPOSE_PROJECT_NAME"] = null } };

    internal Command Build(SharperEnv env) => Compose(env, "build", "sharper");
    internal Command PrepareStore(SharperEnv env) => Compose(env, "run", "--rm", "sharper", "tools", "prepare-store", StoreInContainer);
    internal Command StartDatabase(SharperEnv env) => Compose(env, "up", "-d", "--wait", "db");
    internal Command StopDatabase(SharperEnv env) => Compose(env, "stop", "db");
    internal Command RebaseStore(SharperEnv env) => Compose(env, "run", "--rm", "sharper", "tools", "rebase-migrations", StoreInContainer);
    // The network Compose gives the project; a one-off container on it reaches the world's database as db.
    internal static string Network(SharperEnv env) => env.Project + "_default";

    // The image compose.yaml runs the world's database from: the db service's image line.
    internal string DatabaseImage()
    {
        bool inDb = false;
        foreach (string line in System.IO.File.ReadAllLines(File("compose.yaml")))
        {
            string text = line.Trim();
            if (line.Length > 0 && !char.IsWhiteSpace(line[0])) inDb = false;
            else if (line.Length > 2 && line.StartsWith("  ", StringComparison.Ordinal) && !char.IsWhiteSpace(line[2])) inDb = text == "db:";
            else if (inDb && text.StartsWith("image:", StringComparison.Ordinal) && text["image:".Length..].Trim().Trim('"', '\'') is { Length: > 0 } image)
                return image;
        }
        throw new InvalidDataException("Sharper's compose.yaml names no image for its db service.");
    }
    internal Command Up(SharperEnv env) => Compose(env, "up", "-d", "--build", "--wait", "--wait-timeout", "900");
    // Never removes the database volume unless the player removes the world's data.
    internal Command Down(SharperEnv env, bool removeData = false) => removeData ? Compose(env, "down", "--volumes") : Compose(env, "down");
    internal Command Status(SharperEnv env) => Compose(env, "ps", "--all", "--format", "json");
    internal Command Logs(SharperEnv env, int lines) => Compose(env, "logs", "--no-color", "--tail", lines.ToString(System.Globalization.CultureInfo.InvariantCulture), "sharper");

    // A Tools command in a new Sharper container of its own, as world setup runs them before the world has a session.
    internal Command Tool(SharperEnv env, IReadOnlyDictionary<string, string>? secrets, params string[] arguments) =>
        WithSecrets(Compose(env, ["run", "--rm", .. SecretNames(secrets), "sharper", "tools", .. arguments]), secrets);

    // ----- A launcher session's Tools container -----

    // The idle Sharper container one launcher session runs its Tools commands in (docker exec), so an account action
    // starts no container and no database: it is the sharper service as Compose runs it (the world's network, /world, the
    // service's environment with the database password), started with `compose run`, which also starts the world's
    // database and waits until it is healthy. It runs no server, so it publishes no port and has no health check; init
    // ends it at once when it is stopped. The session removes it (RemoveTools) when it ends.
    internal const string ToolsSettings = """
        # Written by the EveSharper launcher: the idle Sharper container its account actions run in, while the launcher
        # has this world open. It runs no server, so it has no health check.
        services:
          sharper:
            healthcheck:
              disable: true
            init: true

        """;
    const string Entrypoint = "/app/sharper-entrypoint";
    internal static string ToolsContainer(SharperEnv env) => env.Project + "-launcher-tools";
    internal Command StartTools(SharperEnv env, string settingsFile) =>
        ComposeWith(env, [settingsFile], ["run", "-d", "--rm", "--name", ToolsContainer(env), "--entrypoint", "sleep", "sharper", "infinity"]);
    internal Command RemoveTools(SharperEnv env) => new(docker, ["rm", "-f", ToolsContainer(env)]);
    // A Tools command in the session's container, or in the running world's own Sharper container.
    internal Command SessionTool(SharperEnv env, IReadOnlyDictionary<string, string>? secrets, params string[] arguments) =>
        WithSecrets(new(docker, ["exec", .. SecretNames(secrets), ToolsContainer(env), Entrypoint, "tools", .. arguments]), secrets);
    internal Command ServerTool(SharperEnv env, IReadOnlyDictionary<string, string>? secrets, params string[] arguments) =>
        WithSecrets(Compose(env, ["exec", "-T", .. SecretNames(secrets), "sharper", Entrypoint, "tools", .. arguments]), secrets);
    // The project's running containers, one "<name> <service> <one-off: True|False>" line each.
    internal Command RunningContainers(SharperEnv env) =>
        new(docker, ["ps", "--filter", "label=com.docker.compose.project=" + env.Project, "--format",
            "{{.Names}} {{.Label \"com.docker.compose.service\"}} {{.Label \"com.docker.compose.oneoff\"}}"]);

    // Whether a session's containers run, from RunningContainers' lines: the world's database, and the container that
    // takes its commands (the world's own Sharper container, or the session's Tools container).
    internal static bool SessionUp(string running, SharperEnv env, bool server)
    {
        var containers = running.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split(' ')).ToArray();
        return containers.Any(c => c is [_, "db", "False"]) &&
            containers.Any(c => server ? c is [_, "sharper", "False"] : c is [var name, "sharper", _] && name == ToolsContainer(env));
    }

    // Passwords travel only as named environment variables: the command line names them, the child's environment holds them.
    static IEnumerable<string> SecretNames(IReadOnlyDictionary<string, string>? secrets) => (secrets?.Keys ?? []).SelectMany(key => new[] { "-e", key });

    static Command WithSecrets(Command command, IReadOnlyDictionary<string, string>? secrets)
    {
        if (secrets == null) return command;
        var environment = new Dictionary<string, string?>(command.Environment);
        foreach (var (key, value) in secrets) environment[key] = value;
        return command with { Environment = environment };
    }

    internal static Command RemoveImage(string docker) => new(docker, ["image", "rm", Image]);

    // docker compose ps prints one JSON object per line (newer Compose) or one array (older Compose). It lists one-off
    // containers too (compose run: a launcher session's idle Tools container is the sharper service), which run no world:
    // only the world's own containers count.
    internal static StackStatus ParseStatus(string output)
    {
        var services = new List<(string Service, string State, string Health)>();
        void Add(JsonElement item)
        {
            if (item.TryGetProperty("Labels", out var labels) && labels.GetString() is { } text &&
                text.Split(',').Contains("com.docker.compose.oneoff=True", StringComparer.Ordinal)) return;
            services.Add((item.TryGetProperty("Service", out var s) ? s.GetString() ?? "" : "",
                item.TryGetProperty("State", out var st) ? st.GetString() ?? "" : "", item.TryGetProperty("Health", out var h) ? h.GetString() ?? "" : ""));
        }
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] is not ('{' or '[')) continue;
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind == JsonValueKind.Array) foreach (var item in document.RootElement.EnumerateArray()) Add(item);
            else Add(document.RootElement);
        }
        var sharper = services.FirstOrDefault(s => s.Service == "sharper");
        bool running = sharper.State == "running";
        bool healthy = running && sharper.Health == "healthy";
        string summary = services.Count == 0 ? "stopped" : string.Join(", ", services.Select(s => $"{s.Service} {s.State}{(s.Health.Length > 0 ? " (" + s.Health + ")" : "")}"));
        return new(running, healthy, summary);
    }
}
