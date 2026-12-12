using System.IO;

namespace EveSharper.Launcher;

// How to start the EVE client: program, folder, arguments and environment. Sharper's `start-client --dry-run` prints
// this for a hosted world; the launcher then starts exactly that inside its own Windows isolation (start-client itself
// has none). Connect builds the same plan without Sharper's Tools.
internal sealed record ClientLaunch(string Program, string Folder, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?> Environment)
{
    internal const string Profile = "EveSharper";

    internal static ClientLaunch Parse(string output)
    {
        string? program = null, folder = null;
        var arguments = new List<string>();
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("Program: ", StringComparison.Ordinal)) program = line[9..];
            else if (line.StartsWith("Folder: ", StringComparison.Ordinal)) folder = line[8..];
            else if (line.StartsWith("Argument: ", StringComparison.Ordinal)) arguments.Add(line[10..]);
            else if (line.StartsWith("Set: ", StringComparison.Ordinal) && line.IndexOf('=') is var equals and > 5)
                environment[line[5..equals]] = line[(equals + 1)..];
            else if (line.StartsWith("Unset: ", StringComparison.Ordinal)) environment[line[7..]] = null;
        }
        if (program == null || folder == null || arguments.Count == 0)
            throw new InvalidDataException("Sharper's start-client did not describe how to start the client. Fetch a newer Sharper source.");
        return new(program, folder, arguments, environment);
    }

    // The client reaches everything through the launcher's relay on 127.0.0.1.
    internal static ClientLaunch Relayed(string client, IReadOnlyList<string> extra)
    {
        string bin = Path.Combine(client, "tq", "bin64");
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["EO_REMOTEFILECACHEFOLDER"] = Path.Combine(client, "ResFiles"),
            ["EVE_PUBLIC_GATEWAY_ADDRESS"] = "127.0.0.1:26003", ["EVE_CLIENT_SENTRY_DSN"] = LocalClientSettings.CrashSink,
            ["NO_PROXY"] = "127.0.0.1,localhost,::1", ["NO_GRPC_PROXY"] = "127.0.0.1,localhost,::1"
        };
        foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) environment[key] = "http://127.0.0.1:26002/";
        return new(Path.Combine(bin, "exefile.exe"), bin, ["/settingsprofile=" + Profile, "/triPlatform=dx11", "/noconsole", "/LUA:OFF", .. extra], environment);
    }

    // A plan from Sharper must start the client in the folder the launcher isolates, nothing else.
    internal void CheckIn(string client)
    {
        string bin = Path.GetFullPath(Path.Combine(client, "tq", "bin64"));
        if (!Path.GetFullPath(Program).Equals(Path.Combine(bin, "exefile.exe"), StringComparison.OrdinalIgnoreCase) ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder)).Equals(bin, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Sharper's start-client named a program outside this world's EVE client.");
    }
}

// Sharper's Tools, copied out of the image built from the fetched source, run natively with the launcher's bundled
// .NET runtime: build-static-cache loads the client's python27.dll in-process, so it cannot run in a Linux container.
internal sealed class NativeTools(ICommandRunner commands, string dotnet, string folder)
{
    internal const string Folder = "sharper-tools";
    internal string Dll => Path.Combine(folder, "EveSharper.Tools.dll");
    internal bool Present => File.Exists(Dll);

    internal Command Command(params string[] arguments) => new(dotnet, [Dll, .. arguments])
    {
        Environment = new Dictionary<string, string?> { ["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet), ["DOTNET_ROLL_FORWARD"] = null },
        WorkingDirectory = folder
    };

    internal static async Task Extract(ICommandRunner commands, string docker, string destination, IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Copying Sharper's tools out of the image…");
        string name = "evesharper-tools-" + Guid.NewGuid().ToString("N")[..12];
        string temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            await commands.Checked(ComposeStack.CreateContainer(docker, name), "Creating a container from Sharper's image", token);
            await commands.Checked(ComposeStack.CopyTools(docker, name, temp), "Copying Sharper's tools", token);
            if (!File.Exists(Path.Combine(temp, "EveSharper.Tools.dll"))) throw new InvalidDataException("Sharper's image has no /app/tools/EveSharper.Tools.dll.");
            string? old = Directory.Exists(destination) ? destination + ".old-" + Guid.NewGuid().ToString("N") : null;
            if (old != null) Directory.Move(destination, old);
            Directory.Move(temp, destination);
            if (old != null) Directory.Delete(old, true);
        }
        finally
        {
            await commands.Run(ComposeStack.RemoveContainer(docker, name), CancellationToken.None);
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    internal Task<string> BuildStaticCache(string sde, string client, string cache, IProgress<string> progress, CancellationToken token) =>
        commands.Checked(Command("build-static-cache", sde, client, cache), "Building the static cache", token, progress.Report);

    internal static string[] LocalClientOptions(string crypto) => ["--server", "127.0.0.1", "--crypto", crypto, "--chat-tls", "off"];

    internal Task<string> ConfigureClient(string client, IEnumerable<string> options, CancellationToken token) =>
        commands.Checked(Command(["configure-client", client, .. options]), "Configuring the EVE client", token);

    internal async Task<ClientLaunch> StartPlan(string client, IReadOnlyList<string> extra, CancellationToken token)
    {
        string[] arguments = ["start-client", client, "--dry-run", .. extra.Count == 0 ? Array.Empty<string>() : ["--", .. extra]];
        var plan = ClientLaunch.Parse(await commands.Checked(Command(arguments), "Planning the EVE client start", token));
        plan.CheckIn(client);
        return plan;
    }
}
