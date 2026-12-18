using System.IO;

namespace EveSharper.Launcher;

internal enum DockerState { Missing, Stopped, NoCompose, Ready }

// Finds the Docker CLI and engine on this PC, starts Docker Desktop when it is installed but stopped, and installs it
// with winget when the player asks for that.
internal sealed class DockerEngine(ICommandRunner commands, Func<string, bool> fileExists,
    Func<TimeSpan, CancellationToken, Task> delay, IProgress<string> progress)
{
    internal const string InstallNotice = "Installing Docker Desktop with winget. Windows asks for administrator rights. " +
        "Docker Desktop needs WSL 2 and may ask you to restart Windows before it runs.";
    internal static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(4);
    static readonly TimeSpan Poll = TimeSpan.FromSeconds(3);

    // With an install folder's log, winget's install writes into it; Docker's frequent state checks are not logged.
    internal static DockerEngine ForThisPC(IProgress<string> progress, ToolLog? log = null) => new(SystemCommands.Instance, File.Exists, Task.Delay, progress)
    {
        Installer = log == null ? null : new LoggedCommands(SystemCommands.Instance, log)
    };

    // Runs winget's install; null runs it with the engine's own commands.
    internal ICommandRunner? Installer { get; init; }

    static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    internal static string DesktopPath => Path.Combine(ProgramFiles, "Docker", "Docker", "Docker Desktop.exe");
    // A fresh install puts the CLI here; the launcher's own PATH predates the install.
    internal static string InstalledCli => Path.Combine(ProgramFiles, "Docker", "Docker", "resources", "bin", "docker.exe");

    internal static readonly Command WingetInstall = new("winget", ["install", "--id", "Docker.DockerDesktop", "--exact",
        "--source", "winget", "--accept-package-agreements", "--accept-source-agreements"]);

    internal string Cli { get; private set; } = "docker";

    internal async Task<DockerState> Detect(CancellationToken token)
    {
        bool found = false;
        foreach (var candidate in new[] { "docker", InstalledCli })
        {
            if (candidate != "docker" && !fileExists(candidate)) continue;
            try
            {
                if ((await commands.Run(new(candidate, ["version", "--format", "{{.Client.Version}}"]), token)).Output.Length == 0) continue;
            }
            catch (CommandNotFoundException) { continue; }
            Cli = candidate;
            found = true;
            break;
        }
        if (!found) return DockerState.Missing;
        if ((await commands.Run(new(Cli, ["compose", "version", "--short"]), token)).ExitCode != 0) return DockerState.NoCompose;
        return (await commands.Run(new(Cli, ["info", "--format", "{{.ServerVersion}}"]), token)).ExitCode == 0
            ? DockerState.Ready : DockerState.Stopped;
    }

    internal static string Describe(DockerState state) => state switch
    {
        DockerState.Missing => "Docker is not installed. Install Docker Desktop (the launcher can do it with winget).",
        DockerState.NoCompose => "Docker is installed without the Compose plugin. Update Docker Desktop.",
        DockerState.Stopped => "Docker is installed but its engine is not running.",
        _ => "Docker is running."
    };

    // Leaves Docker ready, or throws with what the player has to do.
    internal async Task Ensure(bool install, CancellationToken token, TimeSpan? limit = null)
    {
        var state = await Detect(token);
        if (state == DockerState.Missing)
        {
            if (!install) throw new InvalidOperationException(Describe(state) + " Allow the install, or run: EveSharper.Launcher docker install");
            await Install(token);
            state = await Detect(token);
            if (state == DockerState.Missing)
                throw new InvalidOperationException("Docker Desktop was installed but its command is not available yet. Restart Windows, open Docker Desktop once, then try again.");
        }
        if (state == DockerState.NoCompose) throw new InvalidOperationException(Describe(state));
        if (state == DockerState.Stopped) await Start(token, limit);
    }

    internal async Task Install(CancellationToken token)
    {
        progress.Report(InstallNotice);
        CommandResult result;
        // What winget prints (its progress bars among it) goes to the install's log when there is one, not the status line.
        try { result = await (Installer ?? commands).Run(WingetInstall, token); }
        catch (CommandNotFoundException)
        {
            throw new InvalidOperationException("Windows Package Manager (winget) is missing. Install Docker Desktop from docker.com, then try again.");
        }
        if (result.ExitCode != 0)
            throw new IOException(($"winget could not install Docker Desktop (exit {result.ExitCode}). {result.Tail}".Trim() + result.LogNote).Trim());
        progress.Report("Docker Desktop is installed. If Windows asks for a restart, restart and press the button again.");
    }

    internal async Task Start(CancellationToken token, TimeSpan? limit = null)
    {
        if (!fileExists(DesktopPath))
            throw new InvalidOperationException("Docker's engine is not running and Docker Desktop was not found. Start your Docker engine, then try again.");
        progress.Report("Starting Docker Desktop…");
        commands.Launch(new(DesktopPath, []));
        var waited = TimeSpan.Zero;
        var end = limit ?? StartLimit;
        while (waited < end)
        {
            await delay(Poll, token);
            waited += Poll;
            if ((await commands.Run(new(Cli, ["info", "--format", "{{.ServerVersion}}"]), token)).ExitCode == 0)
            {
                progress.Report("Docker is running.");
                return;
            }
        }
        throw new TimeoutException(Numbers.Text($"Docker Desktop did not answer within {end.TotalMinutes:0} minutes. Open Docker Desktop, finish its setup, then try again."));
    }
}
