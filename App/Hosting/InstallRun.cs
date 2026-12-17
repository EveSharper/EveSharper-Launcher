using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;

namespace EveSharper.Launcher;

// One step of an install: its name (also its part of the status line and its row in the timing table), the steps it
// waits for, and its work.
internal sealed record InstallStep(string Name, IReadOnlyList<string> After, Func<CancellationToken, Task> Work);

internal enum StepOutcome { NotStarted, Done, Failed, Stopped }

// When a step started (null when it never did), how long it ran and how it ended.
internal sealed record StepTime(string Name, DateTime? Start, TimeSpan Duration, StepOutcome Outcome);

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
// Every step is timed, also one that failed or was stopped.
internal sealed class InstallRun
{
    readonly IReadOnlyList<InstallStep> steps;
    readonly StepLines lines;
    readonly StepTime[] times;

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
        times = steps.Select(step => new StepTime(step.Name, null, TimeSpan.Zero, StepOutcome.NotStarted)).ToArray();
    }

    internal IReadOnlyList<StepTime> Times { get { lock (times) return times.ToArray(); } }

    internal async Task Run(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? failure = null;
        var running = new Dictionary<string, Task<bool>>();
        for (int i = 0; i < steps.Count; i++) running[steps[i].Name] = Step(i);
        await Task.WhenAll(running.Values);
        if (failure != null) ExceptionDispatchInfo.Throw(failure);
        token.ThrowIfCancellationRequested();

        async Task<bool> Step(int index)
        {
            var step = steps[index];
            var after = step.After.Select(name => running[name]).ToArray();
            if (!(await Task.WhenAll(after)).All(done => done) || stop.IsCancellationRequested) return false;
            var start = DateTime.Now;
            var clock = Stopwatch.StartNew();
            try
            {
                // On the thread pool, so a step's work that does not yield at once never holds back the others.
                await Task.Run(() => lines.Run(step.Name, () => step.Work(stop.Token)), stop.Token);
                Record(StepOutcome.Done);
                return true;
            }
            catch (Exception error)
            {
                bool first;
                lock (times)
                {
                    first = failure == null && !stop.IsCancellationRequested;
                    if (first) failure = error;
                }
                Record(first ? StepOutcome.Failed : StepOutcome.Stopped);
                stop.Cancel();
                return false;
            }

            void Record(StepOutcome outcome)
            {
                lock (times) times[index] = new(step.Name, start, clock.Elapsed, outcome);
            }
        }
    }

    // The timing summary: one row per step in the plan's order, with its start, duration and outcome, then the total.
    internal static IEnumerable<string> Table(IReadOnlyList<StepTime> times)
    {
        int width = Math.Max("Step".Length, times.Max(time => time.Name.Length));
        var started = times.Where(time => time.Start != null).ToList();
        yield return $"{"Step".PadRight(width)}  Start     Duration  Outcome";
        foreach (var time in times)
            yield return $"{time.Name.PadRight(width)}  {(time.Start is { } at ? at.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "-"),-8}  " +
                $"{(time.Start == null ? "-" : Duration(time.Duration)),8}  {Outcome(time.Outcome)}";
        if (started.Count == 0) yield break;
        var first = started.Min(time => time.Start!.Value);
        var last = started.Max(time => time.Start!.Value + time.Duration);
        yield return $"{"Total".PadRight(width)}  {first.ToString("HH:mm:ss", CultureInfo.InvariantCulture),-8}  {Duration(last - first),8}";
    }

    static string Duration(TimeSpan time) => time.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
        : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");

    static string Outcome(StepOutcome outcome) => outcome switch
    {
        StepOutcome.Done => "done",
        StepOutcome.Failed => "failed",
        StepOutcome.Stopped => "stopped",
        _ => "not started",
    };
}

// The status line while steps run side by side: each running step's latest text, in the order the steps started,
// joined into one line. A line reported outside any step is shown as it is.
internal sealed class StepLines(IProgress<string> target) : IProgress<string>
{
    internal const string Between = " — ";
    readonly AsyncLocal<string?> step = new();
    readonly List<(string Step, string Text)> shown = [];

    public void Report(string value)
    {
        if (step.Value is not { } name) { target.Report(value); return; }
        lock (shown)
        {
            int at = shown.FindIndex(line => line.Step == name);
            if (at < 0) shown.Add((name, value)); else shown[at] = (name, value);
            target.Report(Joined());
        }
    }

    // Runs one step's work with what it reports shown as its part of the line; its part goes when the step ends.
    internal async Task Run(string name, Func<Task> work)
    {
        step.Value = name;
        try { await work(); }
        finally
        {
            lock (shown)
                if (shown.RemoveAll(line => line.Step == name) > 0 && shown.Count > 0) target.Report(Joined());
        }
    }

    string Joined()
    {
        var line = new StringBuilder();
        foreach (var (_, text) in shown) line.Append(line.Length == 0 ? "" : Between).Append(text);
        return line.ToString();
    }
}
