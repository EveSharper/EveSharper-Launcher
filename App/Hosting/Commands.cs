using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace EveSharper.Launcher;

// One external program call: Docker, winget, Sharper's Tools. Builders return these so checks can compare the exact
// command lines without running anything.
internal sealed record Command(string File, IReadOnlyList<string> Arguments)
{
    // A null value removes the variable from the child's environment.
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
    public string? WorkingDirectory { get; init; }
    // The output is not read: a server the program starts keeps the program's pipes open after the program exits
    // (pg_ctl start on Windows), so reading them would wait for that server to end.
    public bool OutputUnread { get; init; }
    // The program and every process it starts end with the launcher (LauncherJob), however the launcher ends.
    public bool EndsWithLauncher { get; init; }
    public override string ToString() => string.Join(' ', new[] { File }.Concat(Arguments).Select(Quote));
    static string Quote(string value) => value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"') ? value : '"' + value.Replace("\"", "\\\"") + '"';
}

internal sealed record CommandResult(int ExitCode, string Output)
{
    // The program's standard output alone; Output also holds its error output.
    public string StandardOutput { get; init; } = "";
    // The install folder's log that holds everything the program printed (LoggedCommands), or null.
    public string? Log { get; init; }
    // One plain line saying why the program stopped: a Docker failure the launcher knows, in its own words, else the last
    // line the program printed that is not progress (an image build's steps, Compose's container lines, a stack trace's
    // frames), at most 300 characters. What the program printed stays in the folder's log (Log).
    internal string Reason
    {
        get
        {
            foreach (var (sign, words) in KnownFailures)
                if (sign.IsMatch(Output)) return words;
            var said = Output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.Length > 0 && !Progress.IsMatch(line)) ?? "";
            return said.Length <= 300 ? said : said[..299] + "…";
        }
    }

    static readonly (System.Text.RegularExpressions.Regex Sign, string Words)[] KnownFailures =
    [
        (new(@"dependency (db )?failed to start|container \S+-db-\d+ exited"), "The world's database stopped while the world was starting."),
        (new(@"Cannot connect to the Docker daemon|error during connect|dockerDesktopLinuxEngine: The system cannot find the file specified"),
            "Docker Desktop is not running."),
        (new(@"port is already allocated|Only one usage of each socket address"), "Another program uses one of the world's ports."),
        (new(@"no space left on device", System.Text.RegularExpressions.RegexOptions.IgnoreCase), "The disk Docker keeps its data on is full."),
    ];

    // An image build's numbered steps, Compose's lines about each image, container, network and volume, and stack frames.
    static readonly System.Text.RegularExpressions.Regex Progress =
        new(@"^(#\d+ |(Image|Container|Network|Volume) \S+ (?!Error)|at \S|--- End of )");

    internal string LogNote => Log == null ? "" : $" Details are in {Log}.";
    // The failure message of a step: one plain line of what failed and why and, when it was logged, where the rest is.
    internal string Failure(string what) => (Reason is { Length: > 0 } why ? $"{what} failed: {Sentence(why)}" : $"{what} failed (exit {ExitCode}).") + LogNote;
    // The reason as a sentence and where the rest is, to follow a message the caller words itself.
    internal string Explained => ((Reason is { Length: > 0 } why ? Sentence(why) : "") + LogNote).Trim();
    // A reason as the end of a sentence.
    internal static string Sentence(string why) => why.EndsWith('.') || why.EndsWith('!') || why.EndsWith('?') || why.EndsWith('…') ? why : why + ".";
}

internal sealed class CommandNotFoundException(string file) : IOException($"{file} was not found on this PC.")
{
    internal string File { get; } = file;
}

internal interface ICommandRunner
{
    // `started` receives the process ID once the program runs. Each program runs with a console of its own (no window),
    // so a Ctrl+Break sent to one (ConsoleBreak) reaches that program alone. `line` receives each output line; with
    // `error`, the lines of the program's error output go there instead.
    Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
        Action<string>? error = null);
    // Starts a program that outlives the launcher, such as Docker Desktop.
    void Launch(Command command);
}

internal sealed class SystemCommands : ICommandRunner
{
    internal static readonly SystemCommands Instance = new();

    static ProcessStartInfo Info(Command command)
    {
        var info = new ProcessStartInfo(command.File) { UseShellExecute = false, CreateNoWindow = true };
        if (command.WorkingDirectory != null) info.WorkingDirectory = command.WorkingDirectory;
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        // Sharper reads EVESHARPER* settings; none of the launcher's own environment may leak into a child.
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("EVESHARPER", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        foreach (var (key, value) in command.Environment)
            if (value == null) info.Environment.Remove(key); else info.Environment[key] = value;
        return info;
    }

    public async Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
        Action<string>? error = null)
    {
        token.ThrowIfCancellationRequested();
        var info = Info(command);
        if (command.OutputUnread)
        {
            Process child;
            try { child = Process.Start(info) ?? throw new IOException("Could not start " + command.File); }
            catch (Win32Exception failure) when (failure.NativeErrorCode is 2 or 3) { throw new CommandNotFoundException(command.File); }
            using (child)
            {
                if (command.EndsWithLauncher) LauncherJob.Hold(child);
                started?.Invoke(child.Id);
                await child.WaitForExitAsync(token);
                return new(child.ExitCode, "");
            }
        }
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        var standard = new StringBuilder();
        DataReceivedEventHandler Received(Action<string>? to, StringBuilder? only) => (_, args) =>
        {
            if (args.Data == null) return;
            lock (output)
            {
                output.Append(args.Data).Append('\n');
                only?.Append(args.Data).Append('\n');
            }
            to?.Invoke(args.Data);
        };
        process.OutputDataReceived += Received(line, standard);
        process.ErrorDataReceived += Received(error ?? line, null);
        try { process.Start(); }
        catch (Win32Exception failure) when (failure.NativeErrorCode is 2 or 3) { throw new CommandNotFoundException(command.File); }
        if (command.EndsWithLauncher) LauncherJob.Hold(process);
        started?.Invoke(process.Id);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        process.WaitForExit();
        lock (output) return new(process.ExitCode, output.ToString().Trim()) { StandardOutput = standard.ToString() };
    }

    public void Launch(Command command)
    {
        var info = Info(command);
        try { using var _ = Process.Start(info); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { throw new CommandNotFoundException(command.File); }
    }
}

internal static class CommandRunnerExtensions
{
    // Runs the command and returns its output, or throws with the command's own message when it fails.
    internal static async Task<string> Checked(this ICommandRunner runner, Command command, string what, CancellationToken token,
        Action<string>? line = null) => (await runner.CheckedResult(command, what, token, line)).Output;

    // As Checked, returning the whole result: a caller that reads what the program printed reads its standard output alone.
    internal static async Task<CommandResult> CheckedResult(this ICommandRunner runner, Command command, string what, CancellationToken token,
        Action<string>? line = null)
    {
        var result = await runner.Run(command, token, line);
        if (result.ExitCode != 0) throw new IOException(result.Failure(what));
        return result;
    }
}
