using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// One running Sharper start-client: one EVE client in the client folder's AppContainer, in a kill-on-close job. The first
// start-client from a folder holds the relay on 127.0.0.1 and starts every client; a later one joins that relay, and the
// first one starts its client for it. The first start-client stays after its own client exits while joined clients run,
// so a client's end is start-client's "exited" line, and the session ends when start-client does.
internal sealed class ClientSession
{
    internal const string StartedLine = "Started the EVE client";
    internal const string ExitedLine = "The EVE client and every process it started exited (code ";
    // How long a start waits for StartedLine. The first start from a folder grants the client's AppContainer read on the
    // whole client folder first, which takes minutes on a slow disk; a start-client that says nothing the launcher knows
    // by then (a Sharper whose wording changed) is stopped, so it cannot hold the world's lock with no end.
    internal static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(10);
    // Lines in which Sharper says why a client did not start or stopped; the player sees them as they are. A start for
    // another world or from another client folder while clients run, another Windows user's start-client holding the
    // world's ports, a first start-client that could not start the joined client, and a first start-client that ended
    // while a joined client ran.
    internal static readonly string[] Reasons =
    [
        "Isolated EVE clients from ",
        "Another start-client on this PC",
        "The start-client whose relay this client would join could not start it",
        "The start-client whose relay carried this client to the world ended"
    ];
    // start-client's line after a Ctrl+Break; the launcher sends that itself, so the player sees no Ctrl+C named.
    const string BrokenLine = "Stopped: Ctrl+C closed the EVE client";
    static readonly Regex StartedProcess = new(@"^Started the EVE client \(process (\d+)\)", RegexOptions.CultureInvariant);
    // start-client's error output: why it refused or stopped. The player sees it once, as the failure, or as progress
    // when start-client ends well.
    readonly List<string> errors = [];
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ICommandRunner commands;
    readonly string program;
    readonly TimeSpan closeLimit, breakLimit;
    volatile bool closing;
    int game, startClient;
    internal Task Completion { get; }
    // Completes when this session's EVE client and every process it started have exited, or start-client ended.
    internal Task ClientExited => exited.Task;

    ClientSession(ICommandRunner commands, Command command, string program, IProgress<string> progress, IDisposable? held,
        TimeSpan closeLimit, TimeSpan breakLimit)
    {
        this.commands = commands;
        this.program = program;
        this.closeLimit = closeLimit;
        this.breakLimit = breakLimit;
        Completion = Run(command, progress, held);
    }

    async Task Run(Command command, IProgress<string> progress, IDisposable? held)
    {
        using (held)
        {
            CommandResult result;
            try
            {
                result = await commands.Run(command, stop.Token, line => Read(line, progress), id => Volatile.Write(ref startClient, id),
                    line => { if (!string.IsNullOrWhiteSpace(line)) lock (errors) errors.Add(line.TrimEnd()); });
            }
            catch (OperationCanceledException) when (closing) { return; }
            finally { exited.TrySetResult(); }
            string said;
            lock (errors) said = string.Join("\n", errors);
            // Closing ends a joined start-client with its first one's, which reports that as a failure; the launcher asked for it.
            if (result.ExitCode != 0 && !closing)
                throw new IOException(Reason(said.Length > 0 ? said : result.Output) ?? (said.Length > 0 ? said[Math.Max(0, said.Length - 900)..] :
                    $"Sharper's start-client stopped the EVE client (exit {result.ExitCode}). {result.Tail}".Trim()));
            foreach (string line in said.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Read(line, progress);
        }
    }

    void Read(string line, IProgress<string> progress)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string shown = line.StartsWith(BrokenLine, StringComparison.Ordinal) ? "Closed the EVE client" + line[BrokenLine.Length..] : line;
        progress.Report(shown.Length > 160 ? shown[..160] : shown);
        if (line.StartsWith(ExitedLine, StringComparison.Ordinal)) exited.TrySetResult();
        else if (line.StartsWith(StartedLine, StringComparison.Ordinal))
        {
            if (StartedProcess.Match(line) is { Success: true } match && int.TryParse(match.Groups[1].Value, out int id)) Volatile.Write(ref game, id);
            started.TrySetResult();
        }
    }

    // The last line of start-client's output in which Sharper says why the client did not start or stopped.
    internal static string? Reason(string output) =>
        output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => Reasons.Any(start => line.StartsWith(start, StringComparison.Ordinal)));

    // Returns once start-client reports the client started; a start-client that ends first reports why, and one that has
    // not said so within startLimit (StartLimit) is stopped and reported. `held` (the install folder's lock) is released
    // when start-client ends.
    internal static async Task<ClientSession> Start(ICommandRunner commands, Command command, string program, IProgress<string> progress,
        CancellationToken token, IDisposable? held = null, TimeSpan? closeLimit = null, TimeSpan? breakLimit = null, TimeSpan? startLimit = null)
    {
        var session = new ClientSession(commands, command, program, progress, held, closeLimit ?? TimeSpan.FromSeconds(5),
            breakLimit ?? TimeSpan.FromSeconds(60));
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limit = startLimit ?? StartLimit;
        try
        {
            var first = await Task.WhenAny(session.started.Task, session.Completion, Task.Delay(limit, waiting.Token));
            waiting.Cancel();
            if (first == session.started.Task) return session;
            token.ThrowIfCancellationRequested();
            if (first != session.Completion)
            {
                string said;
                lock (session.errors) said = string.Join(" ", session.errors);
                throw new IOException($"Sharper's start-client did not say the EVE client started within {Describe(limit)}, so the launcher stopped it. " +
                    "Its Sharper may be newer or older than this launcher expects." + (said.Length > 0 ? " It said: " + said[Math.Max(0, said.Length - 600)..] : ""));
            }
            await session.Completion;
            throw new IOException("Sharper's start-client ended before the EVE client started.");
        }
        catch
        {
            await session.Close();
            throw;
        }
    }

    static string Describe(TimeSpan limit) => limit.TotalMinutes >= 1
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{limit.TotalMinutes:0} minutes")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{limit.TotalSeconds:0.#} seconds");

    // Asks this session's client window to close, so the client saves its settings and start-client ends by itself. EVE
    // ignores that while its window is minimized, so a minimized client, or a start-client still running after the limit,
    // gets Ctrl+Break: it closes its client (the first start-client from the folder: every client that joined it) and
    // takes its permissions back. One that does not end then is killed; its job ends every process in it.
    internal async Task Close()
    {
        closing = true;
        if (!Completion.IsCompleted)
        {
            if (!exited.Task.IsCompleted && AskToClose(Volatile.Read(ref game), program)) await Task.WhenAny(Completion, Task.Delay(closeLimit));
            if (!Completion.IsCompleted && (!await Break() || await Task.WhenAny(Completion, Task.Delay(breakLimit)) != Completion))
                stop.Cancel();
        }
        try { await Completion; }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
    }

    async Task<bool> Break()
    {
        if (Volatile.Read(ref startClient) is not (> 0 and var id)) return false;
        try { return (await commands.Run(ConsoleBreak.For(id), CancellationToken.None)).ExitCode == 0; }
        catch (IOException) { return false; }
    }

    // Asks the window of `program` running as `processId` to close; false when it has no window or it is minimized.
    internal static bool AskToClose(int processId, string program)
    {
        if (processId <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!string.Equals(process.MainModule?.FileName, program, StringComparison.OrdinalIgnoreCase)) return false;
            IntPtr window = process.MainWindowHandle;
            return window != IntPtr.Zero && !IsIconic(window) && process.CloseMainWindow();
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { return false; }
    }

    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
}
