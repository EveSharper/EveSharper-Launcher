using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EveSharper.Launcher;

internal static class Program
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    [STAThread] static int Main(string[] args)
    {
        if (args is ["--terminal"]) return TerminalStandIn();
        if (args is ["--terminal-probe"]) return TerminalProbe();
        if (args.Length == 0)
        {
            // Run the real Shell twice against temporary launcher files. Never read or edit a player profile.
            var dir = Directory.CreateTempSubdirectory("evesharper-prefs-check-");
            try
            {
                var preconfigured = Directory.CreateDirectory(Path.Combine(dir.FullName, "preconfigured"));
                Directory.CreateDirectory(Path.Combine(preconfigured.FullName, "downloads")); // A folder with earlier downloads is accepted.
                var inspect = typeof(App).Assembly.GetType("EveSharper.Launcher.PlayerWorld", true)!
                    .GetMethod("InspectFolder", BindingFlags.Static | BindingFlags.Public)!;
                inspect.Invoke(null, new object[] { preconfigured.FullName });
                File.WriteAllText(Path.Combine(preconfigured.FullName, "other.txt"), "keep");
                try { inspect.Invoke(null, new object[] { preconfigured.FullName }); throw new Exception("Unrelated install folder accepted."); }
                catch (TargetInvocationException error) when (error.InnerException is IOException) { }
                foreach (string phase in new[] { "edit", "reopen", "rows" })
                {
                    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
                    foreach (var arg in new[] { typeof(Program).Assembly.Location, "--server-root", dir.FullName, phase }) start.ArgumentList.Add(arg);
                    using var child = Process.Start(start)!; child.WaitForExit(); if (child.ExitCode != 0) return child.ExitCode;
                }
                if (OperatingSystem.IsWindows())
                {
                    // A launcher command whose output is redirected writes UTF-8, so "…" reads as it is in a file or a pipe.
                    // The support archive is missing, so the command stops right after its first progress line.
                    var cli = new ProcessStartInfo(Path.ChangeExtension(typeof(App).Assembly.Location, ".exe")) { UseShellExecute = false,
                        CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
                    foreach (var arg in new[] { "--folder", Path.Combine(dir.FullName, "cli-world"), "--support-zip", Path.Combine(dir.FullName, "missing.zip"), "tools", "build" })
                        cli.ArgumentList.Add(arg);
                    using var launcher = Process.Start(cli)!;
                    var output = launcher.StandardOutput.ReadToEndAsync();
                    string said = launcher.StandardError.ReadToEnd();
                    launcher.WaitForExit();
                    output.Wait();
                    if (launcher.ExitCode != 1 || !said.Contains("Installing the .NET runtime…", StringComparison.Ordinal))
                        throw new Exception($"Redirected launcher output is not UTF-8 (exit {launcher.ExitCode}): {said}");
                }
                if (OperatingSystem.IsWindows()) Terminal();
                Console.WriteLine("Passed launcher preference checks in two separate processes, the install's step rows in the window, the launcher's UTF-8 redirected output and its terminal console under a pipeline."); return 0;
            }
            finally { dir.Delete(true); }
        }
        // "rows" may name a folder for PrintWindow captures of the window: --server-root <check folder> rows <folder>.
        if (args is not ["--server-root", var dirName, var step, .. var more] || more.Length > (step == "rows" ? 1 : 0) || !Path.GetFileName(dirName).StartsWith("evesharper-prefs-check-") ||
            !string.Equals(Path.GetFullPath(Path.GetDirectoryName(dirName)!), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new Exception("Run this check without arguments.");
        string profile = Path.GetFullPath(dirName), old = Path.Combine(profile,"previous"), draft=Path.Combine(profile,"uninstalled world");
        string activeClient = Path.Combine(profile,"old-client"), clientDraft=Path.Combine(profile,"client draft");
        string shared = Path.Combine(profile,"launcher-preferences.json");
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        if (step=="edit")
        {
            File.WriteAllText(Path.Combine(profile,"world-path.txt"),old);
            File.WriteAllBytes(Path.Combine(profile,"connection.json"),JsonSerializer.SerializeToUtf8Bytes(new{Folder=activeClient,Address="old.invalid",Port=26000,RequireTls=false}));
        }
        var win=new Shell();
        T C<T>(string name) where T:Control => win.FindControl<T>(name) ?? throw new Exception(name);
        void Set(string name,string text)=>C<TextBox>(name).Text=text;
        bool On(string name)=>C<CheckBox>(name).IsChecked==true;
        void Flag(string name,bool value)=>C<CheckBox>(name).IsChecked=value;
        void Call(string name,params object?[] values)=>typeof(Shell).GetMethod(name,Hidden)!.Invoke(win,values);
        void Must(bool ok,string detail){if(!ok)throw new Exception(detail);}
        void Pump(Func<bool> done)
        {
            var limit=Stopwatch.StartNew();
            if (done()) return;
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { if (done() || limit.Elapsed > TimeSpan.FromSeconds(8)) frame.Continue = false; };
            timer.Start();
            try { Dispatcher.UIThread.PushFrame(frame); } finally { timer.Stop(); }
            Must(done(), "Timed out waiting for the UI");
        }
        string cert=Path.Combine(profile,"example.crt"),key=Path.Combine(profile,"private-test.key");
        string[] interfaces = ["192.0.2.20","192.0.2.21"];
        void Interfaces()
        {
            C<ComboBox>("ShareInterface").ItemsSource = interfaces;
            Call("LoadSharing",(object)interfaces);
        }
        void AccountDraft(bool first)
        {
            // Open and cancel the real account form without provisioning a server or creating an account.
            typeof(Shell).GetField("hostReady",Hidden)!.SetValue(win,true);
            Call("NewAccountClick",null,new Avalonia.Interactivity.RoutedEventArgs());
            var form=(CreateAccountSheet)C<ContentControl>("SheetBody").Content!;
            var name=form.FindControl<TextBox>("Username")!;
            var pass=form.FindControl<TextBox>("Password")!;
            var repeat=form.FindControl<TextBox>("RepeatPassword")!;
            if(first)
            {
                name.Text="QA account draft";pass.Text=repeat.Text="fake password must stay in memory";
            }
            else Must(name.Text=="QA account draft" && string.IsNullOrEmpty(pass.Text) && string.IsNullOrEmpty(repeat.Text),"Account draft or password handling failed.");
            Call("CloseSheetClick",null,new Avalonia.Interactivity.RoutedEventArgs());
            Pump(()=>C<ContentControl>("SheetBody").Content==null);
            typeof(Shell).GetField("hostReady",Hidden)!.SetValue(win,false);
        }
        if (step == "rows") { InstallRows(win, more.FirstOrDefault(), Pump, Must); return 0; }
        if(step=="edit")
        {
            Must(!On("JoinTls"),"Older connection setting lost.");
            Set("HostDestination",draft);Set("JoinDestination",clientDraft);Call("UpdateSettings");
            Interfaces();Flag("ShareWorld",true);C<ComboBox>("ShareInterface").SelectedItem=interfaces[1];
            Flag("ShareTls",true);
            Call("SelectSharingFile",false,cert);Call("SelectSharingFile",true,key);
            AccountDraft(true);
            var two=new Shell(); // Both windows loaded the same older settings.
            two.FindControl<TextBox>("ServerAddress")!.Text="should-survive.invalid";
            two.Close();
            Set("ServerPort","12x");
            Pump(()=>File.Exists(shared) && File.ReadAllText(shared).Contains("12x"));
            Must(File.ReadAllText(shared).Contains("should-survive.invalid"),"A second window's unrelated edit was overwritten.");
            Set("ServerAddress","nearly.typed.");Flag("JoinTls",false);
            win.Close(); // Last text and TLS edit have not waited for the timer.
            Must(!Directory.Exists(draft) && !Directory.Exists(clientDraft),"Typing a path created an installation.");
        }
        else
        {
            Must(C<TextBox>("HostDestination").Text==draft && C<TextBox>("JoinDestination").Text==clientDraft,"Draft folders not restored.");
            Must(C<TextBox>("ServerAddress").Text=="nearly.typed." && C<TextBox>("ServerPort").Text=="12x" && !On("JoinTls"),"Typed endpoint or its TLS choice lost on close.");
            Call("UpdateSettings");Interfaces();
            Must(On("ShareWorld") && On("ShareTls") && (string?)C<ComboBox>("ShareInterface").SelectedItem==interfaces[1],"Host settings not restored.");
            AccountDraft(false);
            Must(!File.ReadAllText(shared).Contains("fake password"),"A password was saved.");
            Must(C<Button>("ShareCertificate").Content!.ToString()!.Contains("example.crt") && C<Button>("ShareKey").Content!.ToString()!.Contains("private-test.key"),"Selected certificate paths were lost.");
            Set("HostDestination",old);Call("UpdateSettings");Must(!On("ShareWorld"),"Another world inherited the draft's choices.");
            Set("HostDestination",draft);Call("UpdateSettings");Must(On("ShareWorld")&&On("ShareTls"),"Switching world folders lost settings.");
            // Use the real modal and save its result in this disposable preferences folder.
            const string samplePin="0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
            Call("ConnectionLinkClick",null,new Avalonia.Interactivity.RoutedEventArgs());
            var linkModal=(UserControl)C<ContentControl>("SheetBody").Content!;
            var linkPanel=(StackPanel)linkModal.Content!;
            var paste=linkPanel.Children.OfType<TextBox>().Single();
            var use=linkPanel.Children.OfType<Button>().Single();
            paste.Text="evesharper://test.invalid:26000?tls=off&pin="+samplePin;
            Must(!use.IsEnabled,"Plaintext with a fingerprint was accepted.");
            paste.Text="evesharper://test.invalid:26009?tls=on&pin="+samplePin;
            Pump(()=>use.IsEnabled);
            use.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump(()=>C<ContentControl>("SheetBody").Content==null && C<TextBlock>("JoinStatus").Text=="Server details saved.");
            Must(On("JoinTls") && C<TextBox>("ServerAddress").Text=="test.invalid" && C<TextBox>("ServerPort").Text=="26009","Pasted host settings did not reach Connect.");
            win.Close();win=new Shell();
            Must(On("JoinTls") && C<TextBox>("ServerAddress").Text=="test.invalid" && File.ReadAllText(shared).Contains(samplePin),"Pasted server not remembered after restart.");
            Flag("ShareWorld",false);win.Close();win=new Shell();Call("UpdateSettings");Interfaces();
            Must(!On("ShareWorld") && On("ShareTls") && (string?)C<ComboBox>("ShareInterface").SelectedItem==interfaces[1],"Closing without Play forgot sharing was turned off or lost its options.");
            Set("ServerAddress","127.0.0.1"); Must(On("JoinTls"),"A new host inherited plaintext.");
            Set("ServerPort",""); win.Close();
            win=new Shell();Must(C<TextBox>("ServerPort").Text=="","An explicitly empty port became the default port.");
            if(OperatingSystem.IsWindows())
            {
                // Connect with no client in the saved folder: the click must stop at "Install EVE first.", never reach a
                // client download, a start-client or a server. No game files or hosts are touched.
                const string port="26011";Set("ServerPort",port);
                Flag("JoinTls",false);win.Close();win=new Shell();Must(!On("JoinTls"),"Explicit setting lost.");
                Flag("JoinTls",true);
                typeof(Shell).GetField("clientReady",Hidden)!.SetValue(win,true);
                Call("JoinClick",null,new Avalonia.Interactivity.RoutedEventArgs());
                Pump(()=>!(bool)typeof(Shell).GetField("busy",Hidden)!.GetValue(win)!);
                Must(C<TextBlock>("JoinStatus").Text?.Contains("Install EVE first.")==true,"Connect without a client did not ask for the client: "+C<TextBlock>("JoinStatus").Text);
                Must(typeof(Shell).GetField("joined",Hidden)!.GetValue(win)==null && !Directory.Exists(activeClient),"Connect without a client opened a session or created the client folder.");
                win.Close();win=new Shell();
                Must(On("JoinTls") && C<TextBox>("ServerPort").Text==port,"Failed connection discarded the selected protection.");
                // "Use a client folder…" with a folder that holds no EVE client: the choice is refused in the settings
                // status, nothing is recorded and the panel still says no client is here. Sharper's tools are never built.
                string notClient=Directory.CreateDirectory(Path.Combine(profile,"not a client")).FullName;
                bool oldExisted=Directory.Exists(old);
                Call("UpdateClientPanel");
                Pump(()=>C<Button>("ChooseClientFolder").IsEnabled);
                Call("UseClientFolder",old,notClient);
                Pump(()=>!(bool)typeof(Shell).GetField("busy",Hidden)!.GetValue(win)!);
                Must(C<TextBlock>("SettingsStatus").Text?.Contains(notClient+" is not EVE build 3724492")==true,
                    "A folder without an EVE client was not refused in Settings: "+C<TextBlock>("SettingsStatus").Text);
                Must(C<TextBlock>("ClientFolderText").Text?.StartsWith("No EVE client here yet.")==true,
                    "A refused client folder shows as used: "+C<TextBlock>("ClientFolderText").Text);
                Must(Directory.Exists(old)==oldExisted && !File.Exists(Path.Combine(old,"client-folder.txt")),
                    "A refused client folder changed the installation.");
                win.Close();win=new Shell();
            }
            Must(File.ReadAllText(Path.Combine(profile,"world-path.txt"))==old && File.ReadAllText(Path.Combine(profile,"connection.json")).Contains("old-client"),"A draft changed the active installation.");
            // A world the command line set up as shared (TLS, on the second address, port 26001) shows that sharing, while
            // this window's own saved choice for it says local: sharper.env is the one record both use, and Play runs
            // world setup again only after the player changes the sharing here.
            Directory.CreateDirectory(Path.Combine(old,"world"));
            File.WriteAllText(Path.Combine(old,"world","sharper.env"),"COMPOSE_PROJECT_NAME='sharper-world-check'\nSHARPER_MODE=remote\nSHARPER_BIND='"+interfaces[1]+
                "'\nSHARPER_CONNECTION='evesharper://play.example:26001?tls=on&pin="+new string('A',64)+"'\nSHARPER_PLAYER_PORT=26001\n");
            Set("HostDestination",old);Call("UpdateSettings");Interfaces();
            Must(On("ShareWorld") && On("ShareTls") && (string?)C<ComboBox>("ShareInterface").SelectedItem==interfaces[1],
                "A world set up as shared from the command line shows the window's own choice instead of its sharing.");
            bool Edited()=>(bool)typeof(Shell).GetField("sharingEdited",Hidden)!.GetValue(win)!;
            Must(!Edited(),"Showing the world's sharing counts as a change Play would apply.");
            Flag("ShareTls",false);Must(Edited(),"Turning TLS off is not a change Play applies.");
            win.Close();
        }
        return 0;
    }

    // An install's steps in the real window, each its own row in the plan's order: several steps running side by side
    // each show their own progress, finished ones their time, waiting ones that they wait; a failed step's row gives its
    // reason and stays after the install ends, and the next action clears the rows. The rows, the folder and the Install
    // button stay inside the window at its own size and at its smallest. Stand-in steps run the real plan through the
    // window's own row sink and its own Run, as Install does; nothing is downloaded, built or started. The window is
    // shown off every screen and never activated, so it takes no focus. With a folder, PrintWindow captures go there.
    static void InstallRows(Shell win, string? captures, Action<Func<bool>> pump, Action<bool, string> must)
    {
        const string Download = "Downloading EVE Online - 3724492.zip · 0.15 of 33.19 GB · 9.5 MB/s · 57 min left";
        const string Reason = "Building Sharper's image failed: ERROR: failed to solve: process \"/bin/sh -c dotnet publish src/Sharper.Server " +
            "-c Release -o /app\" did not complete successfully: exit code: 1. Details are in C:\\Users\\player\\EveSharper\\World\\logs\\tools.log.";
        var talks = new Dictionary<string, string> { [InstallPlan.Client] = Download, [InstallPlan.Tools] = "Building Sharper's tools…",
            [InstallPlan.Image] = "Building Sharper's image…" };
        // The window as Install leaves it before its steps start, without the checks it runs when it opens (Docker, GitHub).
        var opened = typeof(Shell).GetMethod("OnLoaded", Hidden, [typeof(object), typeof(EventArgs)])!;
        win.Opened -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), win, opened);
        win.ShowActivated = false;
        win.Position = new PixelPoint(-4000, 100);
        win.Show();
        typeof(Shell).GetMethod("UpdateButtons", Hidden)!.Invoke(win, null);
        T C<T>(string name) where T : Control => win.FindControl<T>(name) ?? throw new Exception(name);
        var view = C<ItemsControl>("InstallSteps");
        var sink = (IProgress<IReadOnlyList<StepRow>>)typeof(Shell).GetField("stepRows", Hidden)!.GetValue(win)!;
        var status = (IProgress<string>)typeof(Shell).GetField("progress", Hidden)!.GetValue(win)!;
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spoke = talks.Keys.ToDictionary(name => name, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        StepLines lines = new(status, sink);
        async Task Step(string name, CancellationToken token)
        {
            await Task.Yield();
            if (!talks.TryGetValue(name, out var text)) return;
            lines.Report(text);
            spoke[name].SetResult();
            if (name == InstallPlan.Image) { await fail.Task; throw new IOException(Reason); }
            await Task.Delay(Timeout.Infinite, token);
        }
        var plan = InstallPlan.Prepare(new StandIn(Step));
        var install = new InstallRun(plan, lines);
        Task Run(Func<Task> action) => (Task)typeof(Shell).GetMethod("Run", Hidden)!.Invoke(win, [action, null])!;
        var installing = Run(() => install.Run(CancellationToken.None));
        List<StepRow> Rows() => view.Items.OfType<StepRow>().ToList();
        Control Row(int i) => view.ContainerFromIndex(i) ?? throw new Exception("No row " + i + " in the window.");
        TextBlock Says(int i) => Row(i).GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("says"));
        int At(string name) => plan.Select(step => step.Name).ToList().IndexOf(name);
        // "done in 0:03", "failed after 1:02:07: <reason>": the state, the step's time, then what follows it.
        static bool Timed(string? says, string state, string then = "") =>
            says != null && System.Text.RegularExpressions.Regex.IsMatch(says, "^" + state + @" \d+(:\d\d){1,2}" + System.Text.RegularExpressions.Regex.Escape(then) + "$");
        Rect InWindow(Control control) => new(control.TranslatePoint(default, win) ?? throw new Exception("Not in the window."), control.Bounds.Size);

        // The rows a step's line posts are shown before the timer the pump waits on ticks.
        pump(() => spoke.Values.All(said => said.Task.IsCompleted) && view.IsVisible && view.ContainerFromIndex(9) is { Bounds.Height: > 0 });
        must(Rows().Select(row => row.Name).SequenceEqual(plan.Select(step => step.Name)), "The rows are not one per step in the plan's order: " +
            string.Join(", ", Rows().Select(row => row.Name)));
        void RunningRows(string size)
        {
            pump(() => Row(9).Bounds.Height > 0);
            foreach (var (name, text) in talks)
                must(Says(At(name)).Text == text, $"The {name} row does not show its own progress at {size}: {Says(At(name)).Text}");
            foreach (string done in new[] { InstallPlan.Docker, InstallPlan.Source, InstallPlan.Runtime, InstallPlan.StaticData })
                must(Timed(Says(At(done)).Text, "done in"), $"The finished {done} row does not show its time at {size}: {Says(At(done)).Text}");
            foreach (string waiting in new[] { InstallPlan.GameData, InstallPlan.World, InstallPlan.ClientSettings })
                must(Says(At(waiting)).Text == "waiting", $"The {waiting} row does not say it waits at {size}: {Says(At(waiting)).Text}");
            Layout(size);
            must(Says(At(InstallPlan.Client)).TextLayout.TextLines.All(line => !line.HasCollapsed), $"The download's progress is cut short at {size}.");
            must(C<TextBlock>("Status").Text?.Contains(StepRowLines.Between) != true, "The status line still joins the steps: " + C<TextBlock>("Status").Text);
        }
        // Every row its own line below the one before, all of them inside the status area and above the folder and the Install
        // button, which stay inside the window.
        void Layout(string size)
        {
            win.UpdateLayout();
            var area = InWindow(C<Control>("HostPanel"));
            double above = area.Top;
            for (int i = 0; i < 10; i++)
            {
                var row = InWindow(Row(i));
                must(row.Height > 0 && row.Top >= above - 0.5, $"Row {i + 1} ({Rows()[i].Name}) is not below the row before it at {size}.");
                must(row.Bottom <= area.Bottom + 0.5, $"Row {i + 1} ({Rows()[i].Name}) is cut off at the bottom of the status area at {size}.");
                above = row.Bottom;
            }
            must(area.Bottom <= InWindow(C<Control>("FolderSelector")).Top + 0.5, $"The rows reach into the installation folder at {size}.");
            var button = InWindow(C<Control>("GameButton"));
            must(button.Height > 0 && button.Bottom <= win.ClientSize.Height + 0.5, $"The Install button is pushed out of the window at {size}.");
        }

        RunningRows("1000 x 630");
        Capture(win, captures, "rows-running.png", pump);
        win.Width = win.MinWidth;
        win.Height = win.MinHeight;
        pump(() => Math.Abs(win.ClientSize.Width - win.MinWidth) < 1 && Math.Abs(win.ClientSize.Height - win.MinHeight) < 1);
        RunningRows("the smallest size");
        Capture(win, captures, "rows-running-smallest.png", pump);
        win.Width = 1000;
        win.Height = 630;

        fail.SetResult();
        pump(() => installing.IsCompleted && Rows() is { Count: 10 } rows && rows[At(InstallPlan.GameData)].State == StepState.NotStarted);
        string image = Says(At(InstallPlan.Image)).Text ?? "";
        must(Timed(image, "failed after", ": " + Reason) && Says(At(InstallPlan.Image)).Classes.Contains("failed"),
            "The failed step's row does not give its reason: " + image);
        foreach (string stopped in new[] { InstallPlan.Client, InstallPlan.Tools })
            must(Timed(Says(At(stopped)).Text, "stopped after"), $"The {stopped} row does not say it was stopped: {Says(At(stopped)).Text}");
        foreach (string never in new[] { InstallPlan.GameData, InstallPlan.World, InstallPlan.ClientSettings })
            must(Says(At(never)).Text == "not started", $"The {never} row does not say it never started: {Says(At(never)).Text}");
        must(view.IsVisible && C<TextBlock>("Status").Text == Reason, "After the failed install the rows are gone or the status does not give the reason.");
        pump(() => Row(9).Bounds.Height > 0);
        Layout("1000 x 630 after the failure");
        Capture(win, captures, "rows-failed.png", pump);
        // The failed install was the Home page's action: the Settings page shows no error of it, and its controls are enabled.
        var navigation = C<Avalonia.Controls.Primitives.SelectingItemsControl>("Navigation");
        navigation.SelectedIndex = 3;
        var settings = C<Control>("SettingsPanel");
        pump(() => settings.IsVisible && settings.Bounds.Height > 0);
        must(string.IsNullOrEmpty(C<TextBlock>("SettingsStatus").Text), "The Settings page shows the Home page's failed install: " + C<TextBlock>("SettingsStatus").Text);
        // The market preset and the portrait pack are not offered yet (disabled in the window's markup), and Remove has
        // nothing to remove in a folder the install never set up.
        string world = (string)typeof(Shell).GetField("worldPath", Hidden)!.GetValue(win)!;
        var notYet = new HashSet<string> { "MarketChoice", "InstallPortraits" };
        if (SetupRemoval.AvailableParts(world, true) == SetupRemoval.Parts.None) notYet.Add("RemoveSetup");
        var greyed = settings.GetVisualDescendants().OfType<Avalonia.Input.InputElement>()
            .Where(control => control is Button or Avalonia.Controls.Primitives.ToggleButton or TextBox or ComboBox or Slider && control.IsEffectivelyVisible && !control.IsEffectivelyEnabled)
            .Select(control => control.Name ?? control.GetType().Name).Where(name => !notYet.Contains(name)).ToList();
        must(settings.IsEffectivelyEnabled && greyed.Count == 0, "After the failed install these Settings controls stay disabled: " + string.Join(", ", greyed));
        navigation.SelectedIndex = 0;
        pump(() => !settings.IsVisible);
        var next = Run(() => Task.CompletedTask);
        pump(() => next.IsCompleted && !view.IsVisible);
        must(view.Items.Count == 0, "The next action did not clear the failed install's rows.");
        win.Close();
    }

    sealed class StandIn(Func<string, CancellationToken, Task> step) : IInstallWork
    {
        public Task Docker(CancellationToken token) => step(InstallPlan.Docker, token);
        public Task Source(CancellationToken token) => step(InstallPlan.Source, token);
        public Task Runtime(CancellationToken token) => step(InstallPlan.Runtime, token);
        public Task StaticData(CancellationToken token) => step(InstallPlan.StaticData, token);
        public Task Client(CancellationToken token) => step(InstallPlan.Client, token);
        public Task Tools(CancellationToken token) => step(InstallPlan.Tools, token);
        public Task Image(CancellationToken token) => step(InstallPlan.Image, token);
        public Task GameData(CancellationToken token) => step(InstallPlan.GameData, token);
        public Task World(CancellationToken token) => step(InstallPlan.World, token);
        public Task ClientSettings(CancellationToken token) => step(InstallPlan.ClientSettings, token);
    }

    // The window as Windows composes it, through PrintWindow (whole content, also off screen), saved as a PNG.
    static void Capture(Window win, string? folder, string name, Action<Func<bool>> pump)
    {
        if (folder == null || !OperatingSystem.IsWindows()) return;
        var frames = Stopwatch.StartNew();
        pump(() => frames.ElapsedMilliseconds > 700);
        IntPtr window = win.TryGetPlatformHandle()!.Handle;
        GetWindowRect(window, out var rect);
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        IntPtr screen = GetDC(IntPtr.Zero), dc = CreateCompatibleDC(screen), bitmap = CreateCompatibleBitmap(screen, width, height);
        IntPtr old = SelectObject(dc, bitmap);
        try
        {
            if (!PrintWindow(window, dc, 2)) throw new Exception("PrintWindow failed.");
            var pixels = new byte[width * height * 4];
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            if (GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref info, 0) != height) throw new Exception("GetDIBits failed.");
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            using var image = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var target = image.Lock()) Marshal.Copy(pixels, 0, target.Address, pixels.Length);
            Directory.CreateDirectory(folder);
            image.Save(Path.Combine(folder, name));
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rectangle { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo
    {
        public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPerMeter, YPerMeter, ColorsUsed, ColorsImportant;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public int[]? Colors;
    }
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rectangle rect);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr gdiObject);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr gdiObject);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);

    // A launcher command whose output goes into a pipeline still joins the terminal's console, so Ctrl+C there reaches
    // it (PowerShell's "| Out-Host"). A terminal stand-in with a console of its own and no window starts the probe with
    // its output redirected; the probe leaves the console it was started in and joins the stand-in's the way the launcher
    // does.
    static void Terminal()
    {
        string said = Run("--terminal", noWindow: true, out int exit);
        if (exit != 0 || said != "attached")
            throw new Exception($"A launcher command with redirected output does not join the terminal's console, so Ctrl+C there cannot reach it (exit {exit}): {said}");
    }

    static string Run(string role, bool noWindow, out int exit)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = noWindow };
        start.ArgumentList.Add(typeof(Program).Assembly.Location); start.ArgumentList.Add(role);
        using var child = Process.Start(start)!;
        string said = child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        exit = child.ExitCode;
        return said;
    }

    static int TerminalStandIn()
    {
        Console.Out.Write(Run("--terminal-probe", noWindow: false, out int exit));
        return exit;
    }

    static int TerminalProbe()
    {
        FreeConsole();
        typeof(App).GetMethod("AttachTerminal", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        var ids = new uint[64];
        uint count = GetConsoleProcessList(ids, (uint)ids.Length);
        Console.Out.Write(ids.Take((int)Math.Min(count, (uint)ids.Length)).Contains((uint)Environment.ProcessId) ? "attached" : "not attached");
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool FreeConsole();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetConsoleProcessList(uint[] ids, uint count);
}
