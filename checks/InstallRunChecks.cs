using System.Collections.Concurrent;
using EveSharper.Launcher;

// The first install's real plan (InstallPlan.Prepare) run with stand-in work: steps that do not need each other run side
// by side, measured with gates (a step holds until the steps it should overlap have finished) and a logical clock; a
// step that fails stops the others and is the one failure reported; the timing table lists every step; the command line
// shows each running step's text and each step's state as it starts and ends. Nothing here waits on time: the one deadline only turns a run that would otherwise
// hang (steps run one after another, or a failure that does not stop the others) into a failed check.
internal static class InstallRunChecks
{
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    internal static async Task Run()
    {
        await Overlap();
        await FailureStopsTheRest();
        await TimingTable();
        await CommandLine();
    }

    // Stand-in work: each step records when it started and ended on a logical clock and does what the check gives it.
    sealed class Work : IInstallWork
    {
        int clock;
        internal readonly ConcurrentDictionary<string, (int Start, int End)> Ran = new();
        internal readonly ConcurrentDictionary<string, TaskCompletionSource> Ended = new();
        internal readonly Dictionary<string, Func<CancellationToken, Task>> Does = [];

        internal readonly ConcurrentDictionary<string, TaskCompletionSource> Begun = new();

        internal Task Finished(string step) => Signal(Ended, step).Task;
        internal Task Started(string step) => Signal(Begun, step).Task;
        static TaskCompletionSource Signal(ConcurrentDictionary<string, TaskCompletionSource> signals, string step) =>
            signals.GetOrAdd(step, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        async Task Do(string step, CancellationToken token)
        {
            int start = Interlocked.Increment(ref clock);
            Ran[step] = (start, 0);
            Signal(Begun, step).TrySetResult();
            if (Does.TryGetValue(step, out var work)) await work(token);
            else await Task.Yield();
            Ran[step] = (start, Interlocked.Increment(ref clock));
            Signal(Ended, step).TrySetResult();
        }

        public Task Docker(CancellationToken token) => Do(InstallPlan.Docker, token);
        public Task Source(CancellationToken token) => Do(InstallPlan.Source, token);
        public Task Runtime(CancellationToken token) => Do(InstallPlan.Runtime, token);
        public Task StaticData(CancellationToken token) => Do(InstallPlan.StaticData, token);
        public Task Client(CancellationToken token) => Do(InstallPlan.Client, token);
        public Task Tools(CancellationToken token) => Do(InstallPlan.Tools, token);
        public Task Image(CancellationToken token) => Do(InstallPlan.Image, token);
        public Task GameData(CancellationToken token) => Do(InstallPlan.GameData, token);
        public Task World(CancellationToken token) => Do(InstallPlan.World, token);
        public Task ClientSettings(CancellationToken token) => Do(InstallPlan.ClientSettings, token);
    }

    sealed class Lines : IProgress<string>
    {
        internal readonly List<string> Shown = [];
        public void Report(string value) { lock (Shown) Shown.Add(value); }
        internal string Last { get { lock (Shown) return Shown[^1]; } }
        internal bool Has(string line) { lock (Shown) return Shown.Contains(line); }
        internal string All { get { lock (Shown) return string.Join("\n", Shown); } }
    }

    // Runs the plan; a run still going at the hang guard is stopped and named.
    static async Task<InstallRun> Install(Work work, string hang, IProgress<string>? lines = null)
    {
        lines ??= new Lines();
        var run = new InstallRun(InstallPlan.Prepare(work), new StepLines(lines, new StepRowLines(lines)));
        using var stop = new CancellationTokenSource();
        var running = run.Run(stop.Token);
        if (await Task.WhenAny(running, Task.Delay(HangGuard)) != running)
        {
            stop.Cancel();
            throw new Exception(hang);
        }
        await running;
        return run;
    }

    // The client download is the long step: the SDK and tools build, the image build and the static data download run
    // while it does (each holds until the client step has started, and the client step until they have finished), and
    // the client settings beside the world setup (held the same way).
    // Every step still starts only once the steps it needs have ended.
    static async Task Overlap()
    {
        var work = new Work();
        work.Does[InstallPlan.Client] = _ => Task.WhenAll(work.Finished(InstallPlan.Tools), work.Finished(InstallPlan.Image), work.Finished(InstallPlan.StaticData));
        foreach (string beside in new[] { InstallPlan.Tools, InstallPlan.Image, InstallPlan.StaticData })
            work.Does[beside] = _ => work.Started(InstallPlan.Client);
        work.Does[InstallPlan.World] = _ => work.Finished(InstallPlan.ClientSettings);
        work.Does[InstallPlan.ClientSettings] = _ => work.Started(InstallPlan.World);
        await Install(work, "Sharper's tools, its image and the static data were not built while the EVE client downloaded, " +
            "or the client settings not beside the world setup: the install ran its steps one after another.");
        var ran = work.Ran;
        foreach (string inside in new[] { InstallPlan.Tools, InstallPlan.Image, InstallPlan.StaticData })
            if (!(ran[InstallPlan.Client].Start < ran[inside].End && ran[inside].End < ran[InstallPlan.Client].End))
                throw new Exception($"{inside} did not run while the EVE client downloaded.");
        foreach (var step in InstallPlan.Prepare(work))
            foreach (string after in step.After)
                if (ran[step.Name].Start < ran[after].End) throw new Exception($"{step.Name} started before {after}, which it needs, had ended.");
        if (InstallPlan.Prepare(work).Count != ran.Count) throw new Exception("Not every step of the install ran.");
    }

    // The image build fails while the client downloads and the tools build: both are stopped (the tools step even fails
    // as it stops), the steps after them never start, and the image's failure is the one the install reports.
    static async Task FailureStopsTheRest()
    {
        var work = new Work();
        var broke = new IOException("Building Sharper's image failed.");
        int stopped = 0;
        work.Does[InstallPlan.Image] = async _ => { await Task.WhenAll(work.Started(InstallPlan.Client), work.Started(InstallPlan.Tools)); throw broke; };
        work.Does[InstallPlan.Client] = async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref stopped); throw; }
        };
        work.Does[InstallPlan.Tools] = async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref stopped); throw new IOException("The tools build ended early."); }
        };
        var said = new Lines();
        var run = new InstallRun(InstallPlan.Prepare(work), new StepLines(said, new StepRowLines(said)));
        using var stop = new CancellationTokenSource();
        var running = run.Run(stop.Token);
        if (await Task.WhenAny(running, Task.Delay(HangGuard)) != running)
        {
            stop.Cancel();
            throw new Exception("A failing step did not stop the steps running beside it.");
        }
        Exception? reported = null;
        try { await running; }
        catch (Exception error) { reported = error; }
        if (reported != broke)
            throw new Exception("The install did not report the failed step's own failure: " +
                (reported == null ? "it did not fail." : reported.GetType().Name + ": " + reported.Message));
        if (stopped != 2) throw new Exception($"{stopped} of the 2 steps running beside the failed one were stopped.");
        foreach (string never in new[] { InstallPlan.GameData, InstallPlan.World, InstallPlan.ClientSettings })
            if (work.Ran.ContainsKey(never)) throw new Exception($"{never} started after a step it needs had failed.");
        var times = run.Times.ToDictionary(time => time.Name, time => time.State);
        if (times.Count(time => time.Value == StepState.Failed) != 1 || times[InstallPlan.Image] != StepState.Failed)
            throw new Exception("The timing did not name the image build as the one failed step.");
        if (times[InstallPlan.Client] != StepState.Stopped || times[InstallPlan.Tools] != StepState.Stopped || times[InstallPlan.World] != StepState.NotStarted)
            throw new Exception("The timing did not show the stopped and the never started steps as such.");
        // The command line says each step's end: the failed one with its reason, the stopped ones, the ones never started.
        foreach (string line in new[] { "Sharper's image: failed after 0:00: Building Sharper's image failed.", "EVE client: stopped after 0:00",
            "Sharper's tools: stopped after 0:00", "World setup: not started" })
            if (!said.Has(line)) throw new Exception($"The command line did not say \"{line}\":\n" + said.All);
    }

    // The timing table has a row for every step of the plan in its order, started or not, with its outcome, then the total.
    static async Task TimingTable()
    {
        var work = new Work();
        work.Does[InstallPlan.Client] = _ => throw new InvalidDataException("No client.");
        InstallRun? run = null;
        try
        {
            var lines = new Lines();
            run = new InstallRun(InstallPlan.Prepare(work), new StepLines(lines, new StepRowLines(lines)));
            await run.Run(CancellationToken.None);
        }
        catch (InvalidDataException) { }
        var rows = InstallRun.Table(run!.Times).ToList();
        var steps = InstallPlan.Prepare(work).Select(step => step.Name).ToList();
        if (rows.Count != steps.Count + 2 || !rows[0].StartsWith("Step", StringComparison.Ordinal) || !rows[^1].StartsWith("Total", StringComparison.Ordinal))
            throw new Exception("The timing table is not a header, one row per step and the total:\n" + string.Join("\n", rows));
        for (int i = 0; i < steps.Count; i++)
            if (!rows[i + 1].StartsWith(steps[i] + " ", StringComparison.Ordinal))
                throw new Exception($"Row {i + 1} of the timing table is not the step {steps[i]}:\n" + string.Join("\n", rows));
        if (!rows.Single(row => row.StartsWith(InstallPlan.Client + " ", StringComparison.Ordinal)).EndsWith("failed", StringComparison.Ordinal) ||
            !rows.Single(row => row.StartsWith(InstallPlan.World + " ", StringComparison.Ordinal)).EndsWith("not started", StringComparison.Ordinal) ||
            !rows.Single(row => row.StartsWith(InstallPlan.Source + " ", StringComparison.Ordinal)).EndsWith("done", StringComparison.Ordinal))
            throw new Exception("The timing table does not show each step's outcome:\n" + string.Join("\n", rows));
    }

    // On the command line, while two steps run their texts share one line in the order the steps started; each step says
    // when it starts and when it is done, with its time; a line reported outside any step is shown as it is.
    static async Task CommandLine()
    {
        var work = new Work();
        var shown = new Lines();
        var lines = new StepLines(shown, new StepRowLines(shown));
        var clientSaid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sdeSaid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string Sde = "Downloading the static data 0.4 / 0.9 GB", Download = "Downloading EVE client 12.4 / 33.2 GB · 11 MB/s · 31 min left";
        // The static data download starts first (it needs nothing), says its line, and is still running when the client says its own.
        work.Does[InstallPlan.StaticData] = async _ => { lines.Report(Sde); sdeSaid.SetResult(); await clientSaid.Task; };
        work.Does[InstallPlan.Client] = async _ =>
        {
            await sdeSaid.Task;
            lines.Report(Download);
            clientSaid.SetResult();
            await work.Finished(InstallPlan.StaticData);
        };
        var run = new InstallRun(InstallPlan.Prepare(work), lines);
        var running = run.Run(CancellationToken.None);
        if (await Task.WhenAny(running, Task.Delay(HangGuard)) != running) throw new Exception("The install with two talking steps did not end.");
        await running;
        foreach (string line in new[] { "Static data download: running", Sde, "EVE client: running", Sde + StepRowLines.Between + Download,
            "Static data download: done in 0:00", "EVE client: done in 0:00", "Client settings: done in 0:00" })
            if (!shown.Has(line)) throw new Exception($"The command line did not say \"{line}\":\n" + shown.All);
        lines.Report("Ready.");
        if (shown.Last != "Ready.") throw new Exception("A line outside any step was not shown as it is: " + shown.Last);
    }
}
