using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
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
                foreach (string phase in new[] { "edit", "reopen" })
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
                Console.WriteLine("Passed launcher preference checks in two separate processes, the launcher's UTF-8 redirected output and its terminal console under a pipeline."); return 0;
            }
            finally { dir.Delete(true); }
        }
        if (args is not ["--server-root", var dirName, var step] || !Path.GetFileName(dirName).StartsWith("evesharper-prefs-check-") ||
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
