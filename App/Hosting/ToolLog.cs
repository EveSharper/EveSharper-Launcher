using System.IO;
using System.Text;

namespace EveSharper.Launcher;

// The install folder's log of what the programs the launcher runs print: Docker, winget, the .NET SDK and Sharper's tools
// (and the EVE client's own Python, which Sharper's build-static-cache runs). The window and the command line show the
// launcher's own step text; a failure shows the program's last lines and names this file. The log holds at most two
// files of MaxBytes: when the current one would pass it, it becomes the previous one (the one before that is deleted).
// It is written only in a folder that is the launcher's (claimed), so an empty folder chosen for a new install stays
// empty until the install starts, and it is open to this Windows user alone, as the world folder is.
internal sealed class ToolLog(string root)
{
    internal const string Folder = "logs", FileName = "tools.log", PreviousName = "tools.1.log";
    internal long MaxBytes { get; init; } = 2L << 20;
    readonly object gate = new();

    internal string Path => System.IO.Path.Combine(root, Folder, FileName);
    string Previous => System.IO.Path.Combine(root, Folder, PreviousName);

    // Whether lines may be written now: the folder is the launcher's. Checked once per command.
    internal bool Open => SetupRemoval.Claimed(root);

    internal void Write(string line)
    {
        lock (gate)
        {
            try
            {
                string folder = System.IO.Path.Combine(root, Folder);
                if (!Directory.Exists(folder)) PrivateAccess.Folder(folder);
                byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                var current = new FileInfo(Path);
                if (current.Exists && current.Length + bytes.Length > MaxBytes) File.Move(Path, Previous, overwrite: true);
                using var file = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                // A single line longer than the whole log keeps its end, where a program says why it stopped.
                if (bytes.Length > MaxBytes) file.Write(bytes, bytes.Length - (int)MaxBytes, (int)MaxBytes);
                else file.Write(bytes);
            }
            // The log never stops the step it records: a full disk or a file another program holds loses lines, not the install.
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Runs work while the status line shows its step text, adding the minutes it has taken once it passes one, so a long
    // step (an image build, the static cache) is seen to move without showing what the programs print.
    internal static async Task<T> Step<T>(IProgress<string> progress, string text, Func<Task<T>> work, TimeSpan? every = null)
    {
        progress.Report(text);
        using var stop = new CancellationTokenSource();
        var started = DateTime.UtcNow;
        var ticking = Tick();
        try { return await work(); }
        finally
        {
            stop.Cancel();
            try { await ticking; } catch (OperationCanceledException) { }
        }

        async Task Tick()
        {
            using var timer = new PeriodicTimer(every ?? TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                int minutes = (int)(DateTime.UtcNow - started).TotalMinutes;
                if (minutes >= 1) progress.Report($"{text} ({minutes} min)");
            }
        }
    }

    internal static async Task Step(IProgress<string> progress, string text, Func<Task> work, TimeSpan? every = null) =>
        await Step(progress, text, async () => { await work(); return true; }, every);
}

// Runs every command through another runner and writes the command line (not its environment, where passwords travel)
// and every line it prints into the install folder's log; the caller still receives the lines. The result names the log.
internal sealed class LoggedCommands(ICommandRunner inner, ToolLog log) : ICommandRunner
{
    internal ToolLog Log => log;

    public async Task<CommandResult> Run(Command command, CancellationToken token, Action<string>? line = null, Action<int>? started = null,
        Action<string>? error = null)
    {
        bool open = log.Open;
        if (open) log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {command}");
        void Record(string text) { if (open && !string.IsNullOrWhiteSpace(text)) log.Write(text); }
        CommandResult result;
        try
        {
            result = await inner.Run(command, token, text => { Record(text); line?.Invoke(text); }, started,
                text => { Record(text); (error ?? line)?.Invoke(text); });
        }
        catch (OperationCanceledException)
        {
            if (open) log.Write("=== stopped");
            throw;
        }
        if (open) log.Write($"=== exit {result.ExitCode}");
        return open ? result with { Log = log.Path } : result;
    }

    public void Launch(Command command)
    {
        if (log.Open) log.Write($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} started {command}");
        inner.Launch(command);
    }
}
