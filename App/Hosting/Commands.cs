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
    // The program's last lines that are not blank, at most 900 characters, whole lines but for a last line longer than that:
    // where a program says why it stopped.
    internal string Tail
    {
        get
        {
            var lines = Output.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).ToArray();
            if (lines.Length == 0) return "";
            if (lines[^1].Length >= 900) return lines[^1][^900..];
            int first = lines.Length - 1, length = lines[^1].Length;
            while (first > 0 && length + lines[first - 1].Length + 1 <= 900) length += lines[--first].Length + 1;
            return string.Join('\n', lines[first..]);
        }
    }
    internal string LogNote => Log == null ? "" : $" Everything it printed is in {Log}.";
    // The failure message of a step: the program's last lines and, when it was logged, where the rest is.
    internal string Failure(string what) => ($"{what} failed (exit {ExitCode}). {Tail}".Trim() + LogNote).Trim();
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
