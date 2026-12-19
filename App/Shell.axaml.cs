using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace EveSharper.Launcher;

public partial class Shell : Window
{
    sealed class StatusProgress(Shell shell) : IProgress<string>
    {
        public void Report(string message)
        {
            if (Dispatcher.UIThread.CheckAccess()) shell.Status.Text = message;
            else Dispatcher.UIThread.Post(() => shell.Status.Text = message);
        }
    }

    // An install's step rows, shown in the order they arrive (always posted, so a clear queued after them comes after them).
    sealed class StepRowsView(Shell shell) : IProgress<IReadOnlyList<StepRow>>
    {
        public void Report(IReadOnlyList<StepRow> rows) => Dispatcher.UIThread.Post(() => shell.ShowSteps(rows));
    }

    readonly LauncherFeed feed = LauncherFeed.Installed();
    readonly CancellationTokenSource lifetime = new();
    Task startupCheck = Task.CompletedTask;
    int refreshNumber;
    bool busy;
    bool hostReady, clientReady;
    TaskCompletionSource? operation;
    bool closing;
    // The Connect folder while EVE clients this launcher opened from it are open, and the world they play on.
    PlayerWorld? joined;
    WorldConnectionLink? joinedLink;
    sealed record Connection(string Folder, string? Address = null, int Port = 26000, bool? RequireTls = null);
    string? sharingCertPath, sharingKeyPath;
    readonly string connectionFile;
    readonly string worldFile;
    string connectionFolder;
    string worldPath;
    PlayerWorld world;
    readonly IProgress<string> progress;
    // The install's steps, one row each, under the host status line: shown while an install runs and after one fails.
    readonly IProgress<IReadOnlyList<StepRow>> stepRows;
    readonly System.Collections.ObjectModel.ObservableCollection<StepRow> shownSteps = [];
    // Newer commits of Sharper's main found for the host and connect folders, by folder, offered until the player accepts;
    // a check that could not reach GitHub keeps its reason instead.
    readonly Dictionary<string, SharperUpdate> sharperUpdates = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> sharperCheckFailures = new(StringComparer.OrdinalIgnoreCase);
    Task sharperCheck = Task.CompletedTask;
    DateTime sharperChecked = DateTime.MinValue;
    static string SettingsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "world-path.txt");

    public Shell()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            SystemDecorations = SystemDecorations.BorderOnly;
            WindowButtons.IsVisible = true;
            Win32Properties.AddWndProcHookCallback(this, CaptionHitTest);
        }
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string? Argument(string key) { int i = Array.IndexOf(arguments, key); return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : null; }
        string profileDirectory = Argument("--server-root") is { } path ? Path.GetFullPath(path) : Path.GetDirectoryName(SettingsFile)!;
        preferences = new LauncherPreferences(profileDirectory);
        worldFile = Path.Combine(profileDirectory, "world-path.txt");
        // A launcher kept beside a Sharper source zip installs in its own folder.
        string? zipFolder = Argument("--world") == null ? PlayerWorld.ZipFolder() : null;
        worldPath = Argument("--world") ?? zipFolder ?? (File.Exists(worldFile) ? File.ReadAllText(worldFile) : Path.Combine(profileDirectory, "World"));
        worldPath = Path.GetFullPath(worldPath);
        connectionFile = Path.Combine(profileDirectory, "connection.json");
        var interfaces = WorldSharing.LanAddresses().Select(a => a.ToString()).ToArray();
        ShareInterface.ItemsSource = interfaces;
        var saved = new Connection(Directory.Exists(Path.Combine(worldPath, "client")) ? worldPath :
            Path.Combine(profileDirectory, "Client"));
        try
        {
            if (File.Exists(connectionFile))
                saved = JsonSerializer.Deserialize<Connection>(File.ReadAllBytes(connectionFile)) ?? saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { JoinStatus.Text = "Choose your connection settings again."; }
        connectionFolder = saved.Folder;
        HostDestination.Text = Argument("--world") != null || zipFolder != null ? worldPath : preferences.Get("host.folder") ?? worldPath;
        JoinDestination.Text = preferences.Get("join.folder") ?? connectionFolder;
        ServerAddress.Text = preferences.Get("join.address") ?? saved.Address;
        ServerPort.Text = preferences.Get("join.port") ?? (saved.Port is > 0 and <= 65535 ? saved.Port : 26000).ToString();
        BindPreferences(saved);
        SelectHostPreferences();
        JoinButton.IsEnabled = PlayerWorld.SupportsLocalPlay;
        if (!PlayerWorld.SupportsLocalPlay) JoinStatus.Text = PlayerWorld.PlatformNotice;
        progress = new StatusProgress(this);
        stepRows = new StepRowsView(this);
        InstallSteps.ItemsSource = shownSteps;
        world = new PlayerWorld(worldPath, progress, steps: stepRows);
        HostDestination.LostFocus += (_, _) => { SelectHostPreferences(); UpdateSettings(); };
        Deactivated += (_, _) => ConcealPasswords();
        Opened += OnLoaded;
        Closing += async (_, e) =>
        {
            if (SheetBody.Content is Sheet open) { e.Cancel = true; if (open.CanDismiss) open.Close(false); return; }
            if (closing) { e.Cancel = true; return; }
            preferenceTimer.Stop();
            if (!discardUnsaved)
            {
                try { preferences.FlushAsync().GetAwaiter().GetResult(); }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    if (await Dialogs.Confirm(this, "Settings could not be saved", ex.Message, "Close without saving"))
                    { discardUnsaved = true; Close(); }
                    return;
                }
            }
            if (!rosterRead.IsCompleted) { e.Cancel = true; await rosterRead; Close(); return; }
            if (!busy && !world.Running && joined == null)
            {
                if (!world.HasSession) return;
                // The window goes at once; the database this session started stops before the launcher ends.
                e.Cancel = true;
                Hide();
                await world.EndSession();
                Close();
                return;
            }
            e.Cancel = true;
            closing = true;
            try
            {
                if (!await Dialogs.Confirm(this, "EveSharper", world.Running ? "Stop your local server and close the launcher?" :
                    "End the launcher session and close?")) return;
                lifetime.Cancel();
                if (operation != null) await operation.Task;
                if (joined is { } game) { await game.CloseClient(); joined = null; joinedLink = null; }
                await world.Stop();
                closing = false;
                Close();
            }
            catch (Exception ex) { Status.Text = JoinStatus.Text = ex.Message; }
            finally { closing = false; }
        };
        Closed += (_, _) => lifetime.Cancel();
    }

    async void OnLoaded(object? sender, EventArgs args)
    {
        Opened -= OnLoaded;
        // The world's database starts in the background, so the first account action finds it running.
        world.OpenSession();
        UpdateButtons();
        if (LauncherUpdates.IsPlayerDownload) _ = UpdateLauncher();
        if (PlayerWorld.SupportsLocalPlay) await RepairOnOpen();
        startupCheck = RefreshOnOpen();
        await startupCheck;
        await CheckSharperUpdates();
    }

    // Asks GitHub whether Sharper's main has moved past the commit the host and connect folders run, at most every ten
    // minutes. It only offers the update: nothing is fetched or built until the player accepts it.
    Task CheckSharperUpdates()
    {
        if (!PlayerWorld.SupportsLocalPlay || !sharperCheck.IsCompleted || DateTime.UtcNow - sharperChecked < TimeSpan.FromMinutes(10)) return sharperCheck;
        sharperChecked = DateTime.UtcNow;
        return sharperCheck = Check();

        async Task Check()
        {
            foreach (string folder in new[] { worldPath, connectionFolder }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var target = new PlayerWorld(folder, progress);
                    var update = Directory.Exists(folder) ? await Task.Run(() => target.CheckSharperUpdate(lifetime.Token)) : null;
                    sharperCheckFailures.Remove(folder);
                    if (update != null) sharperUpdates[folder] = update; else sharperUpdates.Remove(folder);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception ex) { sharperCheckFailures[folder] = ex.Message; }
            }
            UpdateSharperPanel();
        }
    }

    // The Sharper commit the folder of the selected settings tab runs, and the update to main's newest one when there is one.
    void UpdateSharperPanel()
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        string folder = hosted ? worldPath : connectionFolder;
        try
        {
            var target = hosted ? world : new PlayerWorld(folder, progress);
            var shown = target.Shown;
            SharperInstalled.Text = !shown.IsMain ? "This installation builds " + shown.Describe + "."
                : target.InstalledSharper is { } installed ? $"This installation runs Sharper's main at commit {installed.Describe}. Players and the host should run the same commit."
                : "Sharper is not installed here yet. Installing takes the newest commit of Sharper's main.";
        }
        catch (Exception ex) { SharperInstalled.Text = ex.Message; }
        sharperUpdates.TryGetValue(folder, out var update);
        SharperOffer.IsVisible = update != null || sharperCheckFailures.ContainsKey(folder);
        SharperOffer.Text = update is { Newest: { } fromZip, FromZip: true } ? $"Sharper's main has a newer commit, {fromZip.Describe}."
            : update?.Newest is { } newest ? $"Sharper's main has moved on to commit {newest.Describe}."
            : update != null ? $"This folder now also holds {update.Offered}."
            : sharperCheckFailures.TryGetValue(folder, out var failure) ? "Could not check for a Sharper update: " + failure : "";
        UpdateSharper.IsVisible = update != null;
        UpdateSharper.IsEnabled = !busy && PlayerWorld.SupportsLocalPlay && joined == null && !(hosted && world.Running);
        SharperNotice.IsVisible = sharperUpdates.Count != 0;
    }

    // The EVE client the folder of the selected settings tab uses: one the launcher installed or found in the folder, or one
    // the player chose anywhere on this PC.
    void UpdateClientPanel()
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        string folder = hosted ? worldPath : connectionFolder;
        try
        {
            var target = string.IsNullOrEmpty(folder) || !Directory.Exists(folder) ? null : hosted ? world : new PlayerWorld(folder, progress);
            ClientFolderText.Text = target is not { ClientInstalled: true }
                ? "No EVE client here yet. Install downloads one, or use an EVE client (build 3724492) you already have, where it is."
                : $"This installation uses the EVE client in {target.Client}.";
        }
        catch (Exception ex) { ClientFolderText.Text = ex.Message; }
        ChooseClientFolder.IsEnabled = !busy && PlayerWorld.SupportsLocalPlay && joined == null && !(hosted && world.Running) &&
            !string.IsNullOrEmpty(folder);
    }

    async void ClientFolderClick(object? sender, RoutedEventArgs e)
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        string? path = null;
        await Run(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose your EVE client folder (the one with tq in it)" });
            using var folder = folders.FirstOrDefault();
            if (folder == null) return;
            path = folder.TryGetLocalPath() ?? throw new IOException("Choose a folder stored on this device.");
        }, SettingsStatus);
        if (path != null) await UseClientFolder(hosted ? worldPath : connectionFolder, path);
    }

    // Checks the chosen client with Sharper and records it for the installation; a refusal is shown and changes nothing.
    async Task UseClientFolder(string installation, string client)
    {
        await Run(async () =>
        {
            var target = installation == worldPath ? world : new PlayerWorld(installation, new Progress<string>(message => SettingsStatus.Text = message));
            await target.UseClient(client, lifetime.Token);
            SettingsStatus.Text = $"Using the EVE client in {target.Client}.";
        }, SettingsStatus);
        UpdateClientPanel();
    }

    void SharperNoticeClick(object? sender, RoutedEventArgs e)
    {
        SettingsTabs.SelectedIndex = sharperUpdates.ContainsKey(worldPath) ? 0 : 1;
        Navigation.SelectedIndex = 3;
        UpdateSharperPanel();
    }

    // Updates the selected tab's installation to main's newest commit once the player accepts; a failed update keeps the
    // installed commit, its tools and its image.
    async void UpdateSharperClick(object? sender, RoutedEventArgs e)
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        string folder = hosted ? worldPath : connectionFolder;
        if (!sharperUpdates.TryGetValue(folder, out var update)) return;
        await Run(async () =>
        {
            var target = hosted ? world : new PlayerWorld(folder, progress);
            string rebuilt = target.Env != null ? "Sharper's tools and your world's server image" : "Sharper's tools";
            string offer = update.Newest is { } newest
                ? $"This installation runs {update.Installed}. Main is now at commit {newest.Describe}.\n\n" +
                  $"Updating downloads that commit, checks it, and builds {rebuilt} again from it." +
                  (update.FromZip ? " From then on this installation follows Sharper's main." : "")
                : $"This installation runs {update.Installed}. The folder now also holds {update.Offered}.\n\n" +
                  $"Updating unpacks that zip, checks it is Sharper's source, and builds {rebuilt} again from it.";
            if (target.Env != null) offer += " Your world's database is copied first; world restore puts that copy back.";
            if (!await Dialogs.Confirm(this, "Update Sharper?", offer + " If anything fails, the installed version stays as it is. " +
                "Players and the host should run the same Sharper.", "Update")) return;
            await target.UpdateSharper(update, lifetime.Token);
            sharperUpdates.Remove(folder);
            SettingsStatus.Text = "Sharper updated to " + update.Offered + ".";
        }, SettingsStatus);
    }

    nint CaptionHitTest(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        const uint windowHitTest = 0x0084;
        const int titleBar = 2;
        if (message != windowHitTest || TitleGrip.Bounds.Width == 0) return 0;
        // Windows sends signed screen pixels, including negative positions on other monitors.
        var screen = new PixelPoint(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
        var point = TitleGrip.PointToClient(screen);
        if (point.X < 5 || point.X >= TitleGrip.Bounds.Width || point.Y < 5 || point.Y >= TitleGrip.Bounds.Height) return 0;
        handled = true;
        return titleBar;
    }

    void TitlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else BeginMoveDrag(e);
        e.Handled = true;
    }

    void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void MinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void MaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
    void WindowCloseClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || MaximizeGlyph == null) return;
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = Geometry.Parse(maximized ? "M 1.5,4 H 8.5 V 10.5 H 1.5 Z M 4,3 V 1.5 H 10.5 V 8 H 9" : "M 1.5,1.5 H 10.5 V 10.5 H 1.5 Z");
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    async Task UpdateLauncher()
    {
        var activity = new Progress<bool>(active => LauncherActivity.IsVisible = active);
        try
        {
            bool staged = await Task.Run(() => LauncherUpdates.ForUser().Stage(feed, LauncherUpdates.RunningVersion, lifetime.Token, activity));
            if (staged) ToolTip.SetTip(ProjectLink, "GitHub · Launcher update ready for next start");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ToolTip.SetTip(ProjectLink, "GitHub · Launcher update deferred: " + ex.Message); }
        finally { LauncherActivity.IsVisible = false; }
    }

    async Task RefreshOnOpen()
    {
        try { await Refresh(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { if (!busy) UpdateButtons(); }
    }

    // Reads the world's containers and shows whether it runs, with the player link of a shared world.
    async Task Refresh()
    {
        int check = ++refreshNumber;
        if (!PlayerWorld.SupportsLocalPlay) { Status.Text = PlayerWorld.PlatformNotice; return; }
        var target = world;
        if (!target.Configured) return;
        var status = await target.RefreshStatus(lifetime.Token);
        if (check != refreshNumber || target != world) return;
        Status.Text = status.Running ? OnlineText(status.Healthy ? null : status.Summary)
            : status.Summary == "stopped" ? "Your world is stopped." : "World: " + status.Summary;
    }

    string OnlineText(string? starting = null) =>
        (starting == null ? "World online." : $"World starting ({starting}).") +
        (world.ConnectionLink is { } link ? " Players connect with " + link : "");

    // The status line of the page the player is on.
    TextBlock PageStatus() => Navigation.SelectedIndex switch { 1 => JoinStatus, 2 => AccountStatus, 3 => SettingsStatus, _ => Status };

    // Runs a window action. Its error shows on the status line given (the Connect and Settings pages' actions give their
    // own), else on that of the page the action was started from, never on another page.
    async Task Run(Func<Task> action, TextBlock? errors = null)
    {
        if (busy) return;
        errors ??= PageStatus();
        busy = true;
        stepRows.Report([]);
        operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FolderSelector.IsEnabled = EndpointSelector.IsEnabled = false;
        SettingsPanel.IsEnabled = false;
        JoinButton.IsEnabled = RunningActions.IsEnabled = false;
        GameButton.IsEnabled = AccountsPanel.IsEnabled = false;
        try
        {
            await rosterRead;
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            errors.Text = error.Message;
        }
        finally
        {
            busy = false;
            UpdateButtons();
            operation.TrySetResult();
            operation = null;
        }
    }

    // Replaces only the rows that changed, so a row's text updates in place while the others stay as they are.
    void ShowSteps(IReadOnlyList<StepRow> rows)
    {
        if (shownSteps.Count != rows.Count || !shownSteps.Select(row => row.Name).SequenceEqual(rows.Select(row => row.Name)))
        {
            shownSteps.Clear();
            foreach (var row in rows) shownSteps.Add(row);
        }
        else
            for (int i = 0; i < rows.Count; i++)
                if (shownSteps[i] != rows[i]) shownSteps[i] = rows[i];
        InstallSteps.IsVisible = rows.Count > 0;
    }

    void UpdateButtons()
    {
        hostReady = false;
        try { hostReady = PlayerWorld.SupportsLocalPlay && world.Ready; } catch (Exception ex) { Status.Text = ex.Message; }
        GameButton.Content = hostReady ? world.KnownAccounts.Length > 0 ? "Play" : "Set up account" : "Install";
        GameButton.IsEnabled = PlayerWorld.SupportsLocalPlay;
        UpdateAccounts();
        UpdateSettings();
        UpdateSessionControls();
    }

    void NavigationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (world == null || SettingsPanel == null) return;
        if (Navigation.SelectedIndex != 2) ConcealPasswords();
        UpdateFooter();
        if (Navigation.SelectedIndex == 2 && !busy) BeginRosterRead();
        if (Navigation.SelectedIndex == 3) { UpdateSharperPanel(); UpdateClientPanel(); _ = CheckSharperUpdates(); }
    }

    void UpdateFooter()
    {
        bool connect = Navigation.SelectedIndex == 1;
        bool accounts = Navigation.SelectedIndex == 2;
        bool settings = Navigation.SelectedIndex == 3;
        bool install = connect ? !clientReady && joined == null : !hostReady;
        Artwork.IsVisible = Hero.IsVisible = PlayArea.IsVisible = !settings && !accounts;
        AccountsPanel.IsVisible = accounts;
        bool statusBesidePlay = !connect && hostReady && !world.Running;
        Grid.SetRow(HostPanel, statusBesidePlay ? 2 : 0);
        Grid.SetColumnSpan(HostPanel, statusBesidePlay ? 1 : 2);
        HostPanel.Margin = statusBesidePlay ? default : new Thickness(0,0,0,6);
        HostPanel.IsVisible = !connect;
        RunningActions.IsVisible = !connect && world.Running;
        GameButton.IsVisible = !connect && !world.Running;
        JoinPanel.IsVisible = JoinButton.IsVisible = connect;
        SettingsPanel.IsVisible = settings;
        EndpointSelector.IsVisible = connect && !install;
        UseConnectionLink.IsVisible = connect && !install && joined == null;
        UseConnectionLink.IsEnabled = !busy;
        EndpointSelector.IsEnabled = joined == null && !busy;
        FolderSelector.IsVisible = install;
        FolderSelector.IsEnabled = !busy && PlayerWorld.SupportsLocalPlay && joined == null && !world.Running;
        HostDestination.IsVisible = !connect;
        JoinDestination.IsVisible = connect;
        HeroTitle.Text = connect ? "Connect to a server" : "Host a world";
    }

    void UpdateSessionControls()
    {
        if (PlayerWorld.SupportsLocalPlay)
        {
            JoinButton.IsEnabled = !busy && !world.Running;
            clientReady = false;
            try { clientReady = connectionFolder is { Length: > 0 } path && Directory.Exists(path) &&
                new PlayerWorld(path, progress).ClientInstalled; }
            catch (Exception ex) { JoinStatus.Text = ex.Message; }
            JoinButton.Content = joined != null ? "Launch another client" : clientReady ? "Play" : "Install";
            JoinButton.Classes.Set("sessionAction", joined != null);
        }
        // The host status and the install's step rows stay enabled while busy, so a long list scrolls and shows its tips.
        SettingsPanel.IsEnabled = AccountsPanel.IsEnabled = !busy && joined == null;
        GameButton.IsEnabled = !busy && PlayerWorld.SupportsLocalPlay && joined == null;
        RunningActions.IsEnabled = GameButton.IsEnabled;
        AnotherClient.Content = world.ClientCompletion is { IsCompleted: false } ? "Launch another client" : "Launch client";
        UpdateFooter();
    }

    async void BrowseDestinationClick(object? sender, RoutedEventArgs e)
    {
        bool connect = Navigation.SelectedIndex == 1;
        var field = connect ? JoinDestination : HostDestination;
        await Run(async () =>
        {
            string title = connect ? "Choose where to install EVE" : "Choose where to install EVE and your world";
            using var start = Directory.Exists(field.Text) ? await StorageProvider.TryGetFolderFromPathAsync(field.Text) : null;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = start });
            using var folder = folders.FirstOrDefault();
            if (folder == null) return;
            string path = folder.TryGetLocalPath() ?? throw new IOException("Choose a folder stored on this device.");
            field.Text = path;
            if (!connect) { SelectHostPreferences(); UpdateSettings(); }
            if (!connect && File.Exists(Path.Combine(path, ".evesharper-world")))
                Status.Text = "Existing world found. Install will check and reuse it.";
            else (connect ? JoinStatus : Status).Text = "";
        });
    }

    static string SelectedDestination(TextBox field)
    {
        string? path = field.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
            throw new IOException("Choose an installation folder with Browse, or enter its full path.");
        if (File.Exists(path)) throw new IOException("Choose a folder for the installation.");
        return Path.GetFullPath(path);
    }
    Connection CurrentConnection(string folder) => new(folder, ServerAddress.Text?.Trim(),
        int.TryParse(ServerPort.Text, out int port) && port is > 0 and <= 65535 ? port : 26000, JoinTls.IsChecked != false);

    async void JoinClick(object? sender, RoutedEventArgs e)
    {
        await Run(async () =>
        {
            if (!PlayerWorld.SupportsLocalPlay) return;
            // Launch another client: one more start-client on the world the open clients play on.
            if (joined is { } open && joinedLink is { } openLink)
            {
                await open.Join(openLink, lifetime.Token);
                if (open.ClientCompletion is { } clients) _ = FollowClientWindow(clients, hosted: false);
                return;
            }
            if (!clientReady) { await InstallClientAt(SelectedDestination(JoinDestination)); return; }
            if (!int.TryParse(ServerPort.Text, out int port) || port is < 1 or > 65535)
                throw new IOException("Enter a server port from 1 to 65535.");
            var profile = CurrentConnection(connectionFolder);
            bool tls = profile.RequireTls != false;
            string? pin = tls ? preferences.Get(LauncherPreferences.Endpoint(profile.Address ?? "",port.ToString())+".pin") : null;
            var link = new WorldConnectionLink(profile.Address ?? "", port, tls, string.IsNullOrEmpty(pin) ? null : pin);
            var client = new PlayerWorld(profile.Folder, new Progress<string>(message => JoinStatus.Text = message));
            await client.Join(link, lifetime.Token);
            joined = client;
            joinedLink = link;
            JoinStatus.Text = $"Connected to {profile.Address}:{port}. Sign in to EVE with your server account.";
            if (client.ClientCompletion is { } completion)
            {
                _ = FollowClientWindow(completion, hosted: false);
                _ = ObserveJoined(client, completion);
            }
            SaveProfile(connectionFile, JsonSerializer.SerializeToUtf8Bytes(profile));
        }, JoinStatus);
    }

    async void ConnectionLinkClick(object? sender, RoutedEventArgs e)
    {
        string Key(WorldConnectionLink c)=>LauncherPreferences.Endpoint(c.Address,c.Port.ToString());
        var sheet=new WorldConnectionSheet(c=>preferences.Get(Key(c)+".pin"));
        if (!await ShowSheet(sheet,"Use connection details") || sheet.Selection is not {} choice) return;
        ServerAddress.Text=choice.Address;
        ServerPort.Text=choice.Port.ToString();
        JoinTls.IsChecked=choice.Tls;
        Remember(Key(choice),choice.Tls);
        Remember(Key(choice)+".pin",choice.Pin ?? "");
        try { await preferences.FlushAsync(); }
        catch (Exception ex) { JoinStatus.Text="Could not save server details: "+ex.Message; return; }
        JoinStatus.Text="Server details saved.";
    }

    static void SaveProfile(string file, byte[] contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp, contents); File.Move(temp, file, true); }
        finally { File.Delete(temp); }
    }

    async Task InstallClientAt(string path)
    {
        var client = new PlayerWorld(path, new Progress<string>(message => JoinStatus.Text = message));
        await client.InstallClient(lifetime.Token);
        // Sharper's tools start the client; they are built on this PC from Sharper's source, without Docker.
        await client.InstallPlayerTools(lifetime.Token);
        SaveProfile(connectionFile, JsonSerializer.SerializeToUtf8Bytes(CurrentConnection(path)));
        connectionFolder = path;
        JoinStatus.Text = "EVE is installed.";
    }

    async Task ObserveJoined(PlayerWorld game, Task clients)
    {
        try { await clients; JoinStatus.Text = "Disconnected from the server."; }
        catch (Exception ex) { JoinStatus.Text = ex.Message; }
        finally { if (joined == game) { joined = null; joinedLink = null; UpdateSessionControls(); } }
    }

    async void GameClick(object sender, RoutedEventArgs args)
    {
        await Run(async () =>
        {
            if (hostReady)
            {
                if (world.KnownAccounts.Length == 0) { Navigation.SelectedIndex = 2; return; }
                await StartHostedGame();
                return;
            }
            await InstallWorldAt(SelectedDestination(HostDestination));
        });
    }

    // Re-runs world setup only when the player changed the sharing settings in this window since the world's own were
    // shown (a world set up from the command line keeps its sharing), then starts the world if needed and opens EVE on it.
    async Task StartHostedGame()
    {
        if (!PlayerWorld.SupportsLocalPlay) throw new PlatformNotSupportedException(PlayerWorld.PlatformNotice);
        var mode = sharingEdited || world.SavedMode == null ? CurrentMode() : null;
        if (!world.Running) Status.Text = "Starting your world…";
        if (mode != null) { await world.ApplyMode(mode, lifetime.Token); sharingEdited = false; }
        await world.Play(lifetime.Token);
        Status.Text = OnlineText();
        if (world.ClientCompletion is { } session) _ = FollowClientWindow(session, hosted: true);
    }

    // The sharing settings as Sharper's world mode: this PC only, or the chosen home network address on port 26000.
    WorldMode CurrentMode()
    {
        if (ShareWorld.IsChecked != true) return WorldMode.Local();
        if (!System.Net.IPAddress.TryParse(ShareInterface.SelectedItem as string, out var share))
            throw new IOException("Choose your home network address in Settings.");
        string address = share.ToString();
        return ShareTls.IsChecked == true
            ? new WorldMode("remote-tls", address, address, 26000, sharingCertPath, sharingKeyPath)
            : new WorldMode("remote-plaintext", address, address, 26000);
    }

    Task? trackedClient;
    WindowState restoreState;
    async Task FollowClientWindow(Task completion, bool hosted)
    {
        if (closing || lifetime.IsCancellationRequested || completion.IsCompleted) return;
        if (WindowState != WindowState.Minimized) restoreState = WindowState;
        WindowState = WindowState.Minimized;
        if (ReferenceEquals(completion, trackedClient)) return;
        trackedClient = completion;
        try { await completion; }
        catch (Exception ex) { (hosted ? Status : JoinStatus).Text = ex.Message; }
        finally
        {
            if (ReferenceEquals(completion, trackedClient))
            {
                trackedClient = null;
                if (!closing && !lifetime.IsCancellationRequested && IsVisible)
                {
                    if (WindowState == WindowState.Minimized) WindowState = restoreState;
                    Activate();
                    if (hosted && completion.IsCompletedSuccessfully)
                        Status.Text = OnlineText();
                    UpdateButtons();
                }
            }
        }
    }

    async void RetirePilotClick(object? sender, RoutedEventArgs e)
    {
        if (busy || sender is not Button { DataContext: string pilot } button ||
            button.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault()?.DataContext is not WorldAccount account) return;
        var sheet = new RetirePilotSheet(account.Username, pilot);
        if (await ShowSheet(sheet, "Retire character in EVE"))
            await Run(StartHostedGame);
    }

    async Task InstallWorldAt(string folder)
    {
        PlayerWorld.InspectFolder(folder);
        var target = new PlayerWorld(folder, progress, steps: stepRows);
        var mode = CurrentMode();
        bool installDocker = false;
        var docker = await target.DockerStatus(lifetime.Token);
        if (docker == DockerState.Missing)
        {
            if (!await Dialogs.Confirm(this, "Install Docker Desktop?", "Your world runs in Docker, which is not installed on this PC. " +
                DockerEngine.InstallNotice, "Install Docker"))
            {
                Status.Text = DockerEngine.Describe(docker);
                return;
            }
            installDocker = true;
        }
        await target.Prepare(new PrepareOptions(mode, installDocker), lifetime.Token);
        // The rows of a finished install go; its timing is in the install's log.
        stepRows.Report([]);
        SaveProfile(worldFile, System.Text.Encoding.UTF8.GetBytes(folder));
        bool switchedWorld = !string.Equals(worldPath, folder, StringComparison.OrdinalIgnoreCase);
        await world.EndSession();
        worldPath = folder; world = target;
        world.OpenSession();
        if (switchedWorld) SelectHostPreferences();

        if (world.KnownAccounts.Length == 0) { Navigation.SelectedIndex = 2; AccountStatus.Text = "Your world is installed. Create the account you’ll use to play or import characters."; }
        Status.Text = "Your world is ready to play.";
    }

    async void StopClick(object sender, RoutedEventArgs args)
    {
        await Run(async () =>
        {
            if (!await Dialogs.Confirm(this, "Stop your world?", "Everyone will be disconnected. EVE windows opened for this world on this PC will close.", "Stop server")) return;
            await world.Stop();
            Status.Text = "Local server stopped.";
        });
    }

    void UpdateSettings()
    {
        SelectHostPreferences();
        bool idle = !world.Running && joined == null && PlayerWorld.SupportsLocalPlay;
        ShareWorld.IsEnabled = idle;
        SharingOptions.IsEnabled = idle;
        UpdateRemovalAction(idle);
        UpdateSharperPanel();
        UpdateClientPanel();
    }

    void SettingsTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (world != null && RemoveSetup != null && e.Source == SettingsTabs)
        {
            UpdateRemovalAction(!busy && !world.Running && joined == null && PlayerWorld.SupportsLocalPlay);
            UpdateSharperPanel();
            UpdateClientPanel();
        }
    }

    void UpdateRemovalAction(bool idle)
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        try { RemoveSetup.IsEnabled = idle && SetupRemoval.AvailableParts(hosted ? worldPath : connectionFolder, hosted) != SetupRemoval.Parts.None; }
        catch (Exception ex) { RemoveSetup.IsEnabled = false; SettingsStatus.Text = ex.Message; }
    }

    async void RemoveClick(object? sender, RoutedEventArgs e)
    {
        if (busy || world.Running || joined != null) return;
        bool hosted = SettingsTabs.SelectedIndex == 0;
        string folder = hosted ? worldPath : connectionFolder;
        await Run(async () =>
        {
            var choices = SetupRemoval.AvailableParts(folder, hosted);
            if (choices == SetupRemoval.Parts.None) return;
            // The world's Remove also deletes its Docker database volume and image, so the sheet's separate-volume note does not apply.
            var sheet = new RemoveSetupSheet(folder, choices, SetupRemoval.PendingParts(folder), hosted, docker: false);
            if (!await ShowSheet(sheet, "Remove installation")) return;
            var target = hosted ? world : new PlayerWorld(folder, progress);
            string result = await target.Remove(sheet.Selection, lifetime.Token);
            Status.Text = JoinStatus.Text = "";
            SettingsStatus.Text = result;
        }, SettingsStatus);
    }

    async Task RepairOnOpen()
    {
        // Only repair installations which completed setup: reinstall a missing client. Explicit removal is sticky until Install.
        await Run(async () =>
        {
            // An install the earlier launcher made is converted on the first start of this launcher.
            world.AdoptOldInstall();
            new PlayerWorld(connectionFolder, new Progress<string>(m => JoinStatus.Text = m)).AdoptOldInstall();
            bool host = world.Configured && !SetupRemoval.Removed(worldPath, false) && !SetupRemoval.Removed(worldPath, true) &&
                !SetupRemoval.DatabaseRemoved(worldPath);
            if (host && !world.ClientInstalled)
            {
                Status.Text = "Repairing hosted client…";
                await world.InstallClient(lifetime.Token);
                Status.Text = "";
            }
            if (SetupRemoval.Claimed(connectionFolder) && !SetupRemoval.Removed(connectionFolder, false) &&
                (File.Exists(connectionFile) || File.Exists(Path.Combine(connectionFolder, "client-installed"))) &&
                (!host || !Path.GetFullPath(connectionFolder).Equals(Path.GetFullPath(worldPath), StringComparison.OrdinalIgnoreCase)))
            {
                var client = new PlayerWorld(connectionFolder, new Progress<string>(m => JoinStatus.Text = m));
                if (!client.ClientInstalled) { JoinStatus.Text = "Repairing client…"; await InstallClientAt(connectionFolder); }
                await client.ReleaseOldContainer();
                JoinStatus.Text = "";
            }
            await world.ReleaseOldContainer();
            Status.Text = "";
        });
    }

    internal bool HasSavedPassword(string username) => world != null && world.HasPassword(username);
    internal string? ReadSavedPassword(string username) => world.RevealPassword(username);
    void ConcealPasswords()
    {
        foreach (var field in AccountList.GetVisualDescendants().OfType<AccountPasswordField>()) field.Conceal();
    }

    internal async Task<bool> ShowSheet(Sheet sheet, string title)
    {
        var previous = SheetBody.Content; string? previousTitle = SheetTitle.Text;
        var focus = FocusManager?.GetFocusedElement();
        Workspace.IsEnabled = ProjectLink.IsEnabled = false;
        SheetTitle.Text = title; SheetBody.Content = sheet; SheetLayer.IsVisible = true;
        SizeSheet(sheet);
        sheet.Focusable = true; sheet.Focus();
        try { return await sheet.Result.Task; }
        finally
        {
            SheetBody.Content = previous; SheetTitle.Text = previousTitle; SheetLayer.IsVisible = previous != null;
            SizeSheet(previous as Sheet);
            Workspace.IsEnabled = ProjectLink.IsEnabled = previous == null;
            if (focus is Control control && control.IsEffectivelyVisible) control.Focus();
        }
    }

    void LoadSharing(string[] interfaces)
    {
        var path = Path.Combine(hostPreferencePath, "world-sharing.json");
        WorldSharing? saved = null;
        try
        {
            if (File.Exists(path)) saved = JsonSerializer.Deserialize<WorldSharing>(File.ReadAllBytes(path)) ?? throw new JsonException();
            else if (File.Exists(Path.Combine(hostPreferencePath, "share-address.txt")))
                saved = new(File.ReadAllText(Path.Combine(hostPreferencePath, "share-address.txt")).Trim(), false, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { SettingsStatus.Text = "Could not read this world's older sharing settings."; }
        // A world that is set up shows the sharing its world-setup was given, from this window or the command line;
        // the window's own choices are for a world it has not set up yet.
        WorldMode? setUp = null;
        try { setUp = SharperEnv.Read(Path.Combine(hostPreferencePath, "world")) is { } env ? WorldMode.Saved(env) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { SettingsStatus.Text = "Could not read this world's sharing setup: " + ex.Message; }
        string? address = setUp is { Remote: true } ? setUp.Listen : preferences.Get(worldKey + "interface") ?? saved?.Address;
        bool found = address != null && interfaces.Contains(address);
        bool enabled = setUp?.Remote ?? preferences.GetBool(worldKey + "sharing", saved?.Address != null);
        loadingPreferences = true;
        try
        {
            // A missing saved interface must never silently become another adapter.
            ShareInterface.SelectedItem = found ? address : address == null && !enabled ? interfaces.FirstOrDefault() : null;
            sharingCertPath = preferences.Get(worldKey + "certificate") ?? saved?.CertificateFile;
            sharingKeyPath = preferences.Get(worldKey + "key") ?? saved?.KeyFile;
            ShareTls.IsChecked = setUp is { Remote: true } ? setUp.Mode == "remote-tls" : preferences.GetBool(worldKey + "tls", saved?.RequireTls == true);
            ShareWorld.IsChecked = enabled;
        }
        finally { loadingPreferences = false; }
        sharingEdited = false;
        ShowSharingFiles();
    }

    // Whether the player changed the sharing settings since they were shown; only then does Play run world setup again.
    bool sharingEdited;
    void SharingEdited() { if (!loadingPreferences) sharingEdited = true; }

    void ShowSharingFiles()
    {
        ShareCertificate.Content = sharingCertPath == null ? "Choose certificate file…" : $"Certificate · {Path.GetFileName(sharingCertPath)}";
        ShareKey.Content = sharingKeyPath == null ? "Choose private key file…" : $"Private key · {Path.GetFileName(sharingKeyPath)}";
    }

    async void SharingFileClick(object? sender, RoutedEventArgs e)
    {
        bool key = ReferenceEquals(sender, ShareKey);
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = key ? "Choose private key (PEM)" : "Choose certificate (PEM)", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        SelectSharingFile(key, path);
    }

    void SelectSharingFile(bool key, string path)
    {
        if (key) sharingKeyPath = path; else sharingCertPath = path;
        SharingEdited();
        Remember(worldKey + (key ? "key" : "certificate"), path);
        ShowSharingFiles();
    }

    void ShareChanged(object? sender, RoutedEventArgs e)
    {
        if (SharingOptions == null || SharePlainHint == null || ShareCertificateOptions == null) return;
        SharingOptions.IsVisible = ShareWorld.IsChecked == true;
        ShareCertificateOptions.IsVisible = ShareTls.IsChecked == true;
        SharePlainHint.IsVisible = !ShareCertificateOptions.IsVisible;
    }
    internal void SizeSheet(Sheet? sheet)
    {
        bool sourcePicker = sheet is EveSharper.Transfer.MainWindow { HasPreview: false };
        bool compact = sheet is MessageSheet or CreateAccountSheet or RemoveSetupSheet or RetirePilotSheet or WorldConnectionSheet || sourcePicker;
        SheetClose.IsVisible = sheet is not MessageSheet;
        SheetFrame.MaxWidth = sheet is MessageSheet ? 400 : sourcePicker || sheet is RemoveSetupSheet or RetirePilotSheet ? 550 : compact ? 440 : 780;
        SheetFrame.VerticalAlignment = compact ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Stretch;
    }

    void CloseSheetClick(object? sender, RoutedEventArgs e)
    {
        if (SheetBody.Content is Sheet { CanDismiss: true } sheet) sheet.Close(false);
    }

    PlayerWorld? accountWorld;
    Task rosterRead = Task.CompletedTask;
    EveSharper.Transfer.MainWindow? importer;
    bool lastReady;

    void UpdateAccounts()
    {
        bool changed = accountWorld != world || lastReady != hostReady;
        accountWorld = world;
        lastReady = hostReady;
        NewAccountButton.IsEnabled = hostReady && !world.Running;
        if (changed)
        {
            SetRoster([]);
            AccountStatus.Text = hostReady ? "Accounts in this world." : "Install a hosted world to create accounts. You can already preview an import.";
            if (Navigation.SelectedIndex == 2 && hostReady) BeginRosterRead();
        }
        if (world.Running) AccountStatus.Text = "Stop the world to create an account or import characters.";
        AccountSelected(null, null);
    }

    void BeginRosterRead(string? select = null)
    {
        if (!hostReady || !rosterRead.IsCompleted) return;
        // The world's accounts are read once per change: a list already read is shown as it is.
        if (world.Roster is { } kept) ShowRoster(kept, select);
        else rosterRead = RefreshRoster(world, select);
    }

    async Task RefreshRoster(PlayerWorld target, string? select)
    {
        try
        {
            EmptyAccounts.Text = "Reading accounts…";
            var accounts = await Task.Run(() => target.ReadRoster(lifetime.Token), lifetime.Token);
            if (target != world) return;
            ShowRoster(accounts, select);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (target != world) return;
            EmptyAccounts.Text = "Account list unavailable.";
            AccountStatus.Text = ex.Message;
        }
    }

    void ShowRoster(WorldAccount[] accounts, string? select)
    {
        SetRoster(accounts, select);
        AccountStatus.Text = world.Running ? "Stop the world to create an account or import characters." :
            accounts.Length == 0 ? "Create your first account to play in this world." : "Select an account to import characters into it.";
    }

    void SetRoster(WorldAccount[] accounts, string? select = null)
    {
        select ??= (AccountList.SelectedItem as WorldAccount)?.Username;
        AccountList.ItemsSource = accounts;
        AccountList.SelectedItem = accounts.FirstOrDefault(a => string.Equals(a.Username, select, StringComparison.OrdinalIgnoreCase)) ??
            accounts.FirstOrDefault(a => !a.IsDisabled) ?? accounts.FirstOrDefault();
        EmptyAccounts.Text = hostReady ? "No accounts yet." : "No hosted world installed.";
        EmptyAccounts.IsVisible = accounts.Length == 0;
    }

    void AccountSelected(object? sender, SelectionChangedEventArgs? e)
    {
        if (world == null) return;
        var account = AccountList.SelectedItem as WorldAccount;
        if (importer == null) return;
        var target = world;
        bool writable = hostReady && !target.Running && account?.IsDisabled != true;
        importer.RequestAccount = writable && account == null ? () => NewAccountClick(null,new RoutedEventArgs()) : null;
        importer.SetDestination(account?.Username, writable && account != null ? async (file, ct) =>
        {
            await rosterRead;
            await Task.Run(() => target.Import(account.Username, file, ct), ct);
        } : null);
    }


    async void NewAccountClick(object? sender, RoutedEventArgs e)
    {
        if (!hostReady || world.Running) return;
        var target = world;
        string draft = worldKey + "new-account-name";
        var form = new CreateAccountSheet(async (login, password) =>
        {
            await rosterRead;
            // The sheet closes once Sharper reports the account created; the list read that confirms it runs after.
            var shown = new TaskCompletionSource<WorldAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var creation = Task.Run(() => target.CreateAccount(login, password, lifetime.Token, accounts => shown.TrySetResult(accounts)));
            if (await Task.WhenAny(shown.Task, creation) == creation) await creation;
            rosterRead = ConfirmCreation(target, creation, login);
        });
        form.RememberUsername(preferences.Get(draft), value => Remember(draft, value));
        if (!await ShowSheet(form, "Create account")) return;
        Remember(draft, "");
        if (target == world && target.Roster is { } kept) ShowRoster(kept, form.Login);
        await rosterRead;
        UpdateButtons();
    }

    // The background half of a creation: the read of the world's list that confirms the new account.
    async Task ConfirmCreation(PlayerWorld target, Task creation, string login)
    {
        try { await creation; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (target != world) return;
            if (target.Roster is { } kept) SetRoster(kept, login);
            AccountStatus.Text = ex.Message;
            return;
        }
        if (target == world && target.Roster is { } confirmed) ShowRoster(confirmed, login);
    }

    async void ImportAccountsClick(object? sender, RoutedEventArgs e)
    {
        if (importer != null) return;
        importer = new EveSharper.Transfer.MainWindow();
        AccountSelected(null, null);
        try { await ShowSheet(importer, "Import characters"); }
        finally { importer = null; }
    }

    void PageClick(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/EveSharper/EveSharper-Launcher") { UseShellExecute = true }); }
        catch (Exception error) { PageStatus().Text = error.Message; }
    }
}
