using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace EveSharper.Launcher;

// One running Sharper start-client: one EVE client in the client folder's AppContainer, with a kill-on-close job and the
// relay on 127.0.0.1. It stays until the client and every process it started have exited. Several clients are several
// sessions, each closed on its own.
internal sealed class ClientSession
{
    internal const string StartedLine = "Started the EVE client";
    static readonly Regex StartedProcess = new(@"^Started the EVE client \(process (\d+)\)", RegexOptions.CultureInvariant);
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly string program;
    readonly TimeSpan closeLimit;
    int? game;
    internal Task Completion { get; }

    ClientSession(ICommandRunner commands, Command command, string program, IProgress<string> progress, IDisposable? held, TimeSpan closeLimit)
    {
        this.program = program;
        this.closeLimit = closeLimit;
        Completion = Run(commands, command, progress, held);
    }

    async Task Run(ICommandRunner commands, Command command, IProgress<string> progress, IDisposable? held)
    {
        using (held)
        {
            var result = await commands.Run(command, stop.Token, line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                progress.Report(line.Length > 160 ? line[..160] : line);
                if (!line.StartsWith(StartedLine, StringComparison.Ordinal)) return;
                if (StartedProcess.Match(line) is { Success: true } match && int.TryParse(match.Groups[1].Value, out int id)) game = id;
                started.TrySetResult();
            });
            if (result.ExitCode != 0) throw new IOException($"Sharper's start-client stopped the EVE client (exit {result.ExitCode}). {result.Tail}".Trim());
        }
    }

    // Returns once start-client reports the client started; a start-client that ends first reports why. `held` (the
    // install folder's lock) is released when start-client ends.
    internal static async Task<ClientSession> Start(ICommandRunner commands, Command command, string program, IProgress<string> progress,
        CancellationToken token, IDisposable? held = null, TimeSpan? closeLimit = null)
    {
        var session = new ClientSession(commands, command, program, progress, held, closeLimit ?? TimeSpan.FromSeconds(5));
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var first = await Task.WhenAny(session.started.Task, session.Completion, Task.Delay(Timeout.Infinite, waiting.Token));
            waiting.Cancel();
            if (first == session.started.Task) return session;
            token.ThrowIfCancellationRequested();
            await session.Completion;
            throw new IOException("Sharper's start-client ended before the EVE client started.");
        }
        catch
        {
            await session.Close();
            throw;
        }
    }

    // Asks this session's client window to close, so start-client sees its job empty and takes back this start's
    // permissions itself; a client still open after the limit is ended with start-client, whose job ends every process in it.
    internal async Task Close()
    {
        if (!Completion.IsCompleted)
        {
            CloseWindow();
            if (await Task.WhenAny(Completion, Task.Delay(closeLimit)) != Completion) stop.Cancel();
        }
        try { await Completion; }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
    }

    void CloseWindow()
    {
        if (game is not { } id) return;
        try
        {
            using var process = Process.GetProcessById(id);
            if (string.Equals(process.MainModule?.FileName, program, StringComparison.OrdinalIgnoreCase)) process.CloseMainWindow();
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { }
    }
}
