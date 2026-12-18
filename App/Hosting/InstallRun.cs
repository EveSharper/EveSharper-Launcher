using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;

namespace EveSharper.Launcher;

// One step of an install: its name (also its row in the window and in the timing table), the steps it waits for, and its
// work.
internal sealed record InstallStep(string Name, IReadOnlyList<string> After, Func<CancellationToken, Task> Work);

// Waiting until the steps it needs are done, running, or how it ended; NotStarted is a step the install ended without.
internal enum StepState { Waiting, Running, Done, Failed, Stopped, NotStarted }

// One step's row while an install runs and after it: when it started (null before it did), how long it ran, its state and
// its text (the latest line a running step reported, the reason a failed step gave).
internal sealed record StepRow(string Name, DateTime? Start, TimeSpan Duration, StepState State, string? Text = null)
{
    // What the row says beside the step's name: waiting, the running step's latest line, done or stopped with its time,
    // failed with its time and its reason.
    public string Says => State switch
    {
        StepState.Waiting => "waiting",
        StepState.Running => Text ?? "running",
        StepState.Done => "done in " + InstallRun.Duration(Duration),
        StepState.Failed => "failed after " + InstallRun.Duration(Duration) + (Text is { } reason ? ": " + reason : ""),
        StepState.Stopped => "stopped after " + InstallRun.Duration(Duration),
        _ => "not started",
    };

    public bool Running => State == StepState.Running;
    public bool Failed => State == StepState.Failed;
}

// The work of a first install, step by step. The plan below says which steps wait for which; the work decides within a
// step what is already there.
internal interface IInstallWork
{
    Task Docker(CancellationToken token);
    Task Source(CancellationToken token);
    Task Runtime(CancellationToken token);
    Task StaticData(CancellationToken token);
    Task Client(CancellationToken token);
    Task Tools(CancellationToken token);
    Task Image(CancellationToken token);
    Task GameData(CancellationToken token);
    Task World(CancellationToken token);
    Task ClientSettings(CancellationToken token);
}

internal static class InstallPlan
{
    internal const string Docker = "Docker", Source = "Sharper's source", Runtime = ".NET runtime", StaticData = "Static data download",
        Client = "EVE client", Tools = "Sharper's tools", Image = "Sharper's image", GameData = "Game data", World = "World setup",
        ClientSettings = "Client settings";

    // The first install's steps and what each truly needs: the client (download and unpack, the longest step), the .NET
    // SDK and Sharper's tools, and the image run side by side; the game data is built from the client with the tools;
    // the world is set up from the image and the game data; the client is pointed at the world once the game data no
    // longer reads it, beside the world setup.
    internal static IReadOnlyList<InstallStep> Prepare(IInstallWork work) =>
    [
        new(Docker, [], work.Docker),
        new(Source, [], work.Source),
        new(Runtime, [], work.Runtime),
        new(StaticData, [], work.StaticData),
        new(Client, [Source, Runtime], work.Client),
        new(Tools, [Source, Runtime], work.Tools),
        new(Image, [Docker, Source], work.Image),
        new(GameData, [Client, Tools, StaticData], work.GameData),
        new(World, [Image, GameData], work.World),
        new(ClientSettings, [GameData], work.ClientSettings),
    ];
}

// Runs steps side by side, each as soon as the steps it waits for are done. The first step that fails stops the others
// (each cleans up as it does when the player stops it) and is the one failure reported; steps waiting for it never start.
// Every step has a row, published to the window or the command line whenever one changes: waiting, running with what it
// last reported, then done, failed or stopped with its time; the rows are also the install's timing.
internal sealed class InstallRun
{
    readonly IReadOnlyList<InstallStep> steps;
    readonly StepLines lines;
    readonly StepRow[] rows;

    internal InstallRun(IReadOnlyList<InstallStep> steps, StepLines lines)
    {
        var named = new HashSet<string>();
        foreach (var step in steps)
        {
            if (step.After.FirstOrDefault(after => !named.Contains(after)) is { } unknown)
                throw new ArgumentException($"The step {step.Name} waits for {unknown}, which is not listed before it.");
            if (!named.Add(step.Name)) throw new ArgumentException($"The step {step.Name} is listed twice.");
        }
        this.steps = steps;
        this.lines = lines;
        rows = steps.Select(step => new StepRow(step.Name, null, TimeSpan.Zero, StepState.Waiting)).ToArray();
    }

    internal IReadOnlyList<StepRow> Times { get { lock (rows) return rows.ToArray(); } }

    internal async Task Run(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? failure = null;
        var running = new Dictionary<string, Task<bool>>();
        lock (rows) Publish();
        try
        {
            for (int i = 0; i < steps.Count; i++) running[steps[i].Name] = Step(i);
            await Task.WhenAll(running.Values);
        }
        finally
        {
            lock (rows)
            {
                for (int i = 0; i < rows.Length; i++)
                    if (rows[i].State == StepState.Waiting) rows[i] = rows[i] with { State = StepState.NotStarted };
                Publish();
            }
        }
        if (failure != null) ExceptionDispatchInfo.Throw(failure);
        token.ThrowIfCancellationRequested();

        async Task<bool> Step(int index)
        {
            var step = steps[index];
            var after = step.After.Select(name => running[name]).ToArray();
            if (!(await Task.WhenAll(after)).All(done => done) || stop.IsCancellationRequested) return false;
            var start = DateTime.Now;
            var clock = Stopwatch.StartNew();
            Set(new(step.Name, start, TimeSpan.Zero, StepState.Running));
            try
            {
                // On the thread pool, so a step's work that does not yield at once never holds back the others.
                await Task.Run(() => lines.Run(this, index, () => step.Work(stop.Token)), stop.Token);
                Set(new(step.Name, start, clock.Elapsed, StepState.Done));
                return true;
            }
            catch (Exception error)
            {
                lock (rows)
                {
                    bool first = failure == null && !stop.IsCancellationRequested;
                    if (first) failure = error;
                    rows[index] = new(step.Name, start, clock.Elapsed, first ? StepState.Failed : StepState.Stopped, first ? error.Message : null);
                    Publish();
                }
                stop.Cancel();
                return false;
            }

            void Set(StepRow row)
            {
                lock (rows) { rows[index] = row; Publish(); }
            }
        }
    }

    // A running step's latest line becomes its row's text.
    internal void Said(int index, string text)
    {
        lock (rows)
        {
            if (rows[index].State != StepState.Running) return;
            rows[index] = rows[index] with { Text = text };
            Publish();
        }
    }

    // Called holding the rows' lock, so every sink sees the changes in the order they were made.
    void Publish() => lines.Rows.Report(rows.ToArray());

    // The timing summary: one row per step in the plan's order, with its start, duration and outcome, then the total.
    internal static IEnumerable<string> Table(IReadOnlyList<StepRow> times)
    {
        int width = Math.Max("Step".Length, times.Max(time => time.Name.Length));
        var started = times.Where(time => time.Start != null).ToList();
        yield return $"{"Step".PadRight(width)}  Start     Duration  Outcome";
        foreach (var time in times)
            yield return $"{time.Name.PadRight(width)}  {(time.Start is { } at ? at.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "-"),-8}  " +
                $"{(time.Start == null ? "-" : Duration(time.Duration)),8}  {Outcome(time.State)}";
        if (started.Count == 0) yield break;
        var first = started.Min(time => time.Start!.Value);
        var last = started.Max(time => time.Start!.Value + time.Duration);
        yield return $"{"Total".PadRight(width)}  {first.ToString("HH:mm:ss", CultureInfo.InvariantCulture),-8}  {Duration(last - first),8}";
    }

    internal static string Duration(TimeSpan time) => time.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
        : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");

    static string Outcome(StepState state) => state switch
    {
        StepState.Waiting => "waiting",
        StepState.Running => "running",
        StepState.Done => "done",
        StepState.Failed => "failed",
        StepState.Stopped => "stopped",
        _ => "not started",
    };
}

// Where the install's steps report: a line a running step reports becomes its row's text, and the rows go to the window
// or the command line (Rows); a line reported outside any step is shown as it is.
internal sealed class StepLines(IProgress<string> target, IProgress<IReadOnlyList<StepRow>> rows) : IProgress<string>
{
    readonly AsyncLocal<(InstallRun Run, int Index)?> step = new();

    internal IProgress<IReadOnlyList<StepRow>> Rows => rows;

    public void Report(string value)
    {
        if (step.Value is var (run, index)) run.Said(index, value);
        else target.Report(value);
    }

    // Runs one step's work with what it reports going to its row.
    internal async Task Run(InstallRun run, int index, Func<Task> work)
    {
        step.Value = (run, index);
        await work();
    }
}

// The rows as lines, where only lines can be shown (the command line): the running steps' latest texts joined into one
// line in the order they started whenever one of them says something new, and a line for each step that starts or ends,
// with its state.
internal sealed class StepRowLines(IProgress<string> target) : IProgress<IReadOnlyList<StepRow>>
{
    internal const string Between = " — ";
    IReadOnlyList<StepRow> last = [];

    public void Report(IReadOnlyList<StepRow> rows)
    {
        lock (this)
        {
            var before = last.Count == rows.Count && last.Select(row => row.Name).SequenceEqual(rows.Select(row => row.Name)) ? last : null;
            bool said = false;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var was = before?[i];
                if (row.State != (was?.State ?? StepState.Waiting))
                    target.Report(row.Name + ": " + (row.State == StepState.Running ? "running" : row.Says));
                else if (row.State == StepState.Running && row.Text != null && row.Text != was?.Text) said = true;
            }
            if (said)
                target.Report(string.Join(Between, rows.Where(row => row.State == StepState.Running && row.Text != null)
                    .OrderBy(row => row.Start).Select(row => row.Text)));
            last = rows;
        }
    }
}
