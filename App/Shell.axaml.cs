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

    readonly ServerInstallation previousInstallation;
    readonly ServerFeed feed = ServerFeed.Installed();
    ServerInstallation installation = ServerInstallation.ForCurrentUser();
    readonly CancellationTokenSource lifetime = new();
    Version? available;
    Version? installed;
    Task startupCheck = Task.CompletedTask;
    int refreshNumber;
    bool busy;
    bool hostReady, clientReady, updatingSettings;
    TaskCompletionSource? operation;
    bool closing;
    JoinedClient? joined;
    sealed record Connection(string Folder, string? Address = null, int Port = 26000, bool? RequireTls = null);
    string? sharingCertPath, sharingKeyPath;
    readonly string connectionFile;
    readonly string worldFile;
    string? packagePath;
    string connectionFolder;
    string worldPath;
    PlayerWorld world;
    readonly IProgress<string> progress;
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
        if (Argument("--server-root") is { } isolatedServer) installation = new ServerInstallation(Path.GetFullPath(isolatedServer));
        previousInstallation = installation;
        string profileDirectory = Argument("--server-root") is { } path ? Path.GetFullPath(path) : Path.GetDirectoryName(SettingsFile)!;
        preferences = new LauncherPreferences(profileDirectory);
        worldFile = Path.Combine(profileDirectory, "world-path.txt");
        worldPath = Argument("--world") ?? (File.Exists(worldFile) ? File.ReadAllText(worldFile) : Path.Combine(profileDirectory, "World"));
        worldPath = Path.GetFullPath(worldPath);
        installation = InstallationFor(worldPath, previousInstallation);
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
        HostDestination.Text = Argument("--world") != null ? worldPath : preferences.Get("host.folder") ?? worldPath;
        JoinDestination.Text = preferences.Get("join.folder") ?? connectionFolder;
        ServerAddress.Text = preferences.Get("join.address") ?? saved.Address;
        ServerPort.Text = preferences.Get("join.port") ?? (saved.Port is > 0 and <= 65535 ? saved.Port : 26000).ToString();
        BindPreferences(saved);
        SelectHostPreferences();
        JoinButton.IsEnabled = PlayerWorld.SupportsLocalPlay;
        if (!PlayerWorld.SupportsLocalPlay) JoinStatus.Text = PlayerWorld.PlatformNotice;
        packagePath = Argument("--package");
        progress = new StatusProgress(this);
        world = new PlayerWorld(worldPath, installation, progress);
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
            if (!busy && !world.Running && joined == null) return;
            e.Cancel = true;
            closing = true;
            try
            {
                if (!await Dialogs.Confirm(this, "EveSharper", world.Running ? "Stop your local server and close the launcher?" :
                    "End the launcher session and close?")) return;
                lifetime.Cancel();
                if (operation != null) await operation.Task;
                if (PlayerWorld.SupportsLocalPlay && joined is { } game) { await game.Close(); joined = null; }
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
        UpdateButtons();
        if (LauncherUpdates.IsPlayerDownload) _ = UpdateLauncher();
        if (PlayerWorld.SupportsLocalPlay) await RepairOnOpen();
        startupCheck = RefreshOnOpen();
        await startupCheck;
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
            if (staged) ToolTip.SetTip(ProjectLink, "GitHub Â· Launcher update ready for next start");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ToolTip.SetTip(ProjectLink, "GitHub Â· Launcher update deferred: " + ex.Message); }
        finally { LauncherActivity.IsVisible = false; }
    }

    async Task RefreshOnOpen()
    {
        try { await Refresh(); }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
        finally { if (!busy) UpdateButtons(); }
    }

    async Task Refresh()
    {
        int check = ++refreshNumber;
        if (!PlayerWorld.SupportsLocalPlay) { Status.Text = PlayerWorld.PlatformNotice; return; }
        installed = installation.Read()?.Version;
        var latest = packagePath == null ? await feed.Latest(lifetime.Token) : feed.OpenLocal(packagePath).Version;
        if (check != refreshNumber) return;
        available = null;
        if (latest == null)
            SettingsStatus.Text = installed == null ? "The first public server package is pending." : "";
        else if (!feed.TrustConfigured)
            SettingsStatus.Text = "Update the launcher to verify server downloads.";
        else
        {
            available = latest;

        }
    }

    async Task Run(Func<Task> action, bool connecting = false)
    {
        if (busy) return;
        busy = true;
        operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FolderSelector.IsEnabled = EndpointSelector.IsEnabled = false;
        SettingsPanel.IsEnabled = false;
        JoinButton.IsEnabled = RunningActions.IsEnabled = false;
        ReleaseButton.IsEnabled = GameButton.IsEnabled = AccountsPanel.IsEnabled = false;
        try
        {
            await rosterRead;
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (connecting) JoinStatus.Text = error.Message;
            else Status.Text = SettingsStatus.Text = AccountStatus.Text = error.Message;
        }
        finally
        {
            busy = false;
            UpdateButtons();
            operation.TrySetResult();
            operation = null;
        }
    }

    void UpdateButtons()
    {
        hostReady = false;
        try { hostReady = PlayerWorld.SupportsLocalPlay && world.Ready; } catch (Exception ex) { Status.Text = ex.Message; }
        GameButton.Content = hostReady ? world.KnownAccounts.Length > 0 ? "Play" : "Set up account" : "Install";
        GameButton.IsEnabled = PlayerWorld.SupportsLocalPlay;
        UpdateAccounts();
        UpdateSettings();
        ReleaseButton.IsEnabled = PlayerWorld.SupportsLocalPlay && !world.Running;
        UpdateSessionControls();
        UpdateBuildLabel();
    }

    void UpdateBuildLabel() => BuildLabel.Text = Navigation.SelectedIndex != 1 && installed != null
        ? $"EVE 3724492 Â· Server {installed}" : "EVE 3724492";

    void NavigationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (world == null || SettingsPanel == null) return;
        if (Navigation.SelectedIndex != 2) ConcealPasswords();
        UpdateFooter();
        UpdateBuildLabel();
        if (Navigation.SelectedIndex == 2 && !busy) BeginRosterRead();
    }

    void UpdateFooter()
    {
        bool connect = Navigation.SelectedIndex == 1;
        bool accounts = Navigation.SelectedIndex == 2;
        bool settings = Navigation.SelectedIndex == 3;
        bool install = connect ? !clientReady && joined == null : !hostReady;
        Artwork.IsVisible = PlayArea.IsVisible = !settings && !accounts;
        AccountsPanel.IsVisible = accounts;
        bool statusBesidePlay = !connect && hostReady && !world.Running;
        Grid.SetRow(HostPanel, statusBesidePlay ? 2 : 0);
        Grid.SetColumnSpan(HostPanel, statusBesidePlay ? 1 : 2);
        HostPanel.Margin = statusBesidePlay ? default : new Thickness(0,0,0,6);
        HostPanel.IsVisible = !connect;
        RunningActions.IsVisible = !connect && world.Running;
        GameButton.IsVisible = !connect && !world.Running;
        ReleaseButton.IsVisible = Navigation.SelectedIndex == 0 && !world.Running && hostReady && installed != null && available > installed;
        GameButton.CornerRadius = ReleaseButton.IsVisible ? new CornerRadius(4,0,4,4) : new CornerRadius(4);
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
                new PlayerWorld(path, installation, progress).ClientInstalled; }
            catch (Exception ex) { JoinStatus.Text = ex.Message; }
            JoinButton.Content = joined != null ? "Launch another client" : clientReady ? "Play" : "Install";
            JoinButton.Classes.Set("sessionAction", joined != null);
        }
        HostPanel.IsEnabled = SettingsPanel.IsEnabled = AccountsPanel.IsEnabled = !busy && joined == null;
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
        }, connecting: connect);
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
            if (joined is { } existing)
            {
                if (await existing.LaunchAnother(lifetime.Token))
                {
                    _ = FollowClientWindow(existing.Completion, hosted: false);
                    return;
                }
                await existing.Completion;
            }
            if (!clientReady) { await InstallClientAt(SelectedDestination(JoinDestination)); return; }
            if (!int.TryParse(ServerPort.Text, out int port) || port is < 1 or > 65535)
                throw new IOException("Enter a server port from 1 to 65535.");
            var profile = CurrentConnection(connectionFolder);
            bool tls = profile.RequireTls != false;
            string? pin = tls ? preferences.Get(LauncherPreferences.Endpoint(profile.Address,port.ToString())+".pin") : null;
            var endpoint = await WorldEndpoint.ConnectWithPin(profile.Address, port, tls, lifetime.Token,pin);
            var client = new PlayerWorld(profile.Folder, installation, new Progress<string>(message => JoinStatus.Text = message));
            var game = await client.Join(endpoint, lifetime.Token);
            joined = game;
            JoinStatus.Text = $"Connected to {profile.Address}:{port}. Sign in to EVE with your server account.";
            _ = FollowClientWindow(game.Completion, hosted: false);
            _ = ObserveJoined(game);
            SaveProfile(connectionFile, JsonSerializer.SerializeToUtf8Bytes(profile));
        }, connecting: true);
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
        var client = new PlayerWorld(path, installation, new Progress<string>(message => JoinStatus.Text = message));
        await client.InstallClient(lifetime.Token);
        SaveProfile(connectionFile, JsonSerializer.SerializeToUtf8Bytes(CurrentConnection(path)));
        connectionFolder = path;
        JoinStatus.Text = "EVE is installed.";
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    async Task ObserveJoined(JoinedClient game)
    {
        try { await game.Completion; JoinStatus.Text = "Disconnected from the server."; }
        catch (Exception ex) { JoinStatus.Text = ex.Message; }
        finally { if (joined == game) { joined = null; UpdateSessionControls(); } }
    }

    async void ReleaseClick(object sender, RoutedEventArgs args)
    {
        var version = available;
        if (version == null || installed == null || installed >= version) { await Run(Refresh); return; }
        ReleaseButton.Content = "Updatingâ€¦";
        try
        {
            await Run(async () =>
            {
                Status.Text = $"Installing server {version}â€¦";
                await InstallSelected(version);
                installed = installation.Read()!.Version;
                Status.Text = $"Server {installed} is installed.";
            });
        }
        finally { ReleaseButton.Content = "Update"; }
    }

    async Task InstallSelected(Version version)
    {
        var previous = installation.Read();
        bool updateWorld = previous != null && previous.Version < version && world.Ready;
        if (packagePath == null) await installation.Install(feed, version, lifetime.Token);
        else
        {
            var local = feed.OpenLocal(packagePath);
            if (local.Version != version) throw new InvalidDataException("The selected release changed.");
            await installation.Install(version, local.Copy, lifetime.Token);
        }
        var current = installation.Read()!;
        if (updateWorld && current.Version == version)
        {
            try { await world.Prepare(lifetime.Token); }
            catch { installation.RestoreAfterFailedSetup(previous!,current); throw; }
        }
        installed = current.Version;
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
            string destination = SelectedDestination(HostDestination);
            string? mode = PlayerWorld.SavedDatabaseMode(destination) ?? (DockerDatabase.IsChecked == true ? "docker" : null);
            string? portraits = InstallPortraits.IsChecked == true && !Directory.Exists(Path.Combine(destination, "portraits"))
                ? Path.Combine(destination, "portraits.zip") : null;
            await InstallWorldAt(destination, portraits, mode);
        });
    }

    async Task StartHostedGame()
    {
        if (world.Running)
        {
            await world.Start(true, lifetime.Token);
            Status.Text = world.SharingHint;
            if (world.ClientCompletion is { } group) _ = FollowClientWindow(group, hosted: true);
            return;
        }
        Status.Text = "Starting your local worldâ€¦";
        System.Net.IPAddress? share = null;
        if (ShareWorld.IsChecked == true && !System.Net.IPAddress.TryParse(ShareInterface.SelectedItem as string, out share))
            throw new IOException("Choose your home network address in Settings.");
        var sharing = new WorldSharing(share?.ToString(), ShareTls.IsChecked == true, sharingCertPath, sharingKeyPath);
        SaveProfile(Path.Combine(worldPath, "world-sharing.json"), JsonSerializer.SerializeToUtf8Bytes(sharing));
        await world.Start(true, lifetime.Token, shareAddress: share, sharing: sharing);
        Status.Text = world.SharingHint;
        if (world.ClientCompletion is { } session) _ = FollowClientWindow(session, hosted: true);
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
                        Status.Text = world.SharingHint;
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

    async Task InstallWorldAt(string folder, string? portraits = null, string? mode = null)
    {
        PlayerWorld.InspectFolder(folder);
        var selected = InstallationFor(folder, previousInstallation);
        string? loose = ServerInstallation.LooseServer(folder);
        if (loose != null && selected.Read() == null) await selected.AdoptFromInstalled(folder, previousInstallation, lifetime.Token);
        async Task UsePackage(Version version, Func<string,CancellationToken,Task> verifiedCopy)
        {
            if (loose != null && selected.Read() == null) await selected.AdoptVerifiedZip(loose, version, verifiedCopy, lifetime.Token);
            else await selected.Install(version, verifiedCopy, lifetime.Token);
        }
        var localPackage = PlayerWorld.FindPackage(folder);
        if (localPackage != null)
        {
            var local = feed.OpenLocal(localPackage);
            await UsePackage(local.Version, local.Copy);
        }
        else if (selected.Read() == null)
        {
            if (packagePath != null)
            {
                var local = feed.OpenLocal(packagePath);
                await UsePackage(local.Version, local.Copy);
            }
            else
            {
                var latest = await feed.Latest(lifetime.Token) ?? throw new IOException("Place the signed Sharper server release in the installation folder. No public release is available yet.");
                await UsePackage(latest, (file, ct) => feed.Download(latest,file,ct));
            }
        }
        var target = new PlayerWorld(folder, selected, progress);
        if (!target.Ready || portraits != null || mode != null)
            await target.Prepare(lifetime.Token, portraits, mode);
        SaveProfile(worldFile, System.Text.Encoding.UTF8.GetBytes(folder));
        bool switchedWorld = !string.Equals(worldPath, folder, StringComparison.OrdinalIgnoreCase);
        worldPath = folder; world = target;
        if (switchedWorld) SelectHostPreferences();
        installation = selected; installed = selected.Read()?.Version;

        if (world.KnownAccounts.Length == 0) { Navigation.SelectedIndex = 2; AccountStatus.Text = "Your world is installed. Create the account youâ€™ll use to play or import characters."; }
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

    void UpdateDatabaseChoice()
    {
        if (world == null) return;
        try
        {
            string? path = hostReady ? worldPath : HostDestination.Text?.Trim();
            string? mode = !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && Directory.Exists(path)
                ? PlayerWorld.SavedDatabaseMode(path) : null;
            bool docker = (mode ?? preferences.Get("install.database")) == "docker";
            bool restore = updatingSettings; updatingSettings = true;
            try { DockerDatabase.IsChecked = docker; PortableDatabase.IsChecked = !docker; }
            finally { updatingSettings = restore; }
            PortableDatabase.IsEnabled = DockerDatabase.IsEnabled = mode == null;
            DatabaseHint.Text = mode == null ? "Portable runs on this PC. Docker requires a running Docker engine." : "This world already uses " + (mode == "docker" ? "Docker." : "portable PostgreSQL.");
        }
        catch (Exception ex) { DatabaseHint.Text = ex.Message; }
    }

    void UpdateSettings()
    {
        SelectHostPreferences();
        UpdateDatabaseChoice();
        UpdateCatalog();
        updatingSettings = true;
        bool portraitsInstalled = hostReady && Directory.Exists(Path.Combine(worldPath, "portraits"));
        InstallPortraits.IsChecked = portraitsInstalled || preferences.GetBool(hostReady ? worldKey + "portraits" : "install.portraits", false);
        updatingSettings = false;
        bool idle = !world.Running && joined == null && PlayerWorld.SupportsLocalPlay;
        ShareWorld.IsEnabled = idle;
        SharingOptions.IsEnabled = idle;
        InstallPortraits.IsEnabled = idle && (!hostReady || !Directory.Exists(Path.Combine(worldPath, "portraits")));
        UpdateRemovalAction(idle);
        PortraitHint.Text = portraitsInstalled ? "Installed. Sharper serves these NPC portraits when you play." :
            hostReady && InstallPortraits.IsChecked == true ? "Selected, but the pack is not installed. Switch this off and on to retry." :
            assets.Portraits != null ? "Download the optional agent pictures for this world." :
            hostReady ? "Place portraits.zip in your world folder, then enable this option to install the NPC pictures." :
            "Place portraits.zip in the folder beside Install, then enable this option before installing your world.";
    }

    WorldAssetCatalog assets = WorldAssetCatalog.Empty;
    (PlayerWorld World, Version? Version, bool Ready)? catalogFor;
    sealed record MarketOption(string? Id, string Name) { public override string ToString() => Name; }

    void UpdateCatalog()
    {
        var target = (world, installed, hostReady);
        if (catalogFor != target)
        {
            catalogFor = target;
            assets = WorldAssetCatalog.Empty;
            ShowMarketChoices();
            if (hostReady) _ = LoadCatalog(target);
        }
        MarketChoice.IsEnabled = hostReady && !world.Running && !busy && assets.MarketPresets.Length > 0;
        UpdateMarketAction();
    }

    async Task LoadCatalog((PlayerWorld World, Version? Version, bool Ready) target)
    {
        try
        {
            var result = await target.World.AssetCatalog(lifetime.Token);
            if (target != catalogFor || lifetime.IsCancellationRequested) return;
            assets = result;
            ShowMarketChoices();
            UpdateSettings();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (target == catalogFor) MarketHint.Text = ex.Message; }
    }

    void ShowMarketChoices()
    {
        var choices = new List<MarketOption> { new(null, "No starter orders") };
        choices.AddRange(assets.MarketPresets.Select(p => new MarketOption(p.Id, p.Name)));
        bool previous = updatingSettings; updatingSettings = true;
        try
        {
            MarketChoice.ItemsSource = choices;
            MarketChoice.SelectedItem = choices.FirstOrDefault(c => c.Id == preferences.Get(worldKey + "market")) ?? choices[0];
        }
        finally { updatingSettings = previous; }
        MarketHint.Text = choices.Count == 1 ? "No market presets are available for this release." : "Apply a preset while the world is stopped.";
    }

    void MarketChoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (MarketChoice?.SelectedItem is MarketOption option) Remember(worldKey + "market", option.Id);
        UpdateMarketAction();
    }
    void UpdateMarketAction()
    {
        if (ApplyMarket == null) return;
        ApplyMarket.IsVisible = MarketChoice.SelectedItem is MarketOption { Id: not null };
        ApplyMarket.IsEnabled = MarketChoice.IsEnabled;
    }

    async void ApplyMarketClick(object? sender, RoutedEventArgs e)
    {
        if (!hostReady || world.Running || MarketChoice.SelectedItem is not MarketOption { Id: { } id } option) return;
        await Run(async () =>
        {
            if (await Dialogs.Confirm(this, "Apply market preset?", $"Add the starter orders from {option.Name} to this world?"))
                SettingsStatus.Text = await world.ApplyMarketPreset(id, lifetime.Token);
        });
    }

    void SettingsTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (world != null && RemoveSetup != null && e.Source == SettingsTabs)
            UpdateRemovalAction(!busy && !world.Running && joined == null && PlayerWorld.SupportsLocalPlay);
    }

    void UpdateRemovalAction(bool idle)
    {
        bool hosted = SettingsTabs.SelectedIndex == 0;
        try { RemoveSetup.IsEnabled = idle && SetupRemoval.AvailableParts(hosted ? worldPath : connectionFolder, hosted) != SetupRemoval.Parts.None; }
        catch (Exception ex) { RemoveSetup.IsEnabled = false; SettingsStatus.Text = ex.Message; }
    }

    async void PortraitsChanged(object? sender, RoutedEventArgs e)
    {
        if (updatingSettings || !preferencesReady || loadingPreferences) return;
        Remember(hostReady ? worldKey + "portraits" : "install.portraits", InstallPortraits.IsChecked == true);
        if (!hostReady || InstallPortraits.IsChecked != true || busy) return;
        await Run(async () =>
        {
            await world.AddPortraits(lifetime.Token);
            SettingsStatus.Text = "Agent portraits installed.";
        });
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
            var sheet = new RemoveSetupSheet(folder, choices, SetupRemoval.PendingParts(folder),
                hosted, hosted && PlayerWorld.SavedDatabaseMode(folder) == "docker");
            if (!await ShowSheet(sheet, "Remove installation")) return;
            var selection = sheet.Selection;
            string result = await Task.Run(() => SetupRemoval.Remove(folder, selection), lifetime.Token);
            installed = SetupRemoval.Removed(worldPath, true) ? null : installation.Read()?.Version;
            Status.Text = JoinStatus.Text = "";
            SettingsStatus.Text = result;
        });
    }

    async Task RepairOnOpen()
    {
        // Only repair installations which completed setup. Explicit removal is sticky until Install.
        await Run(async () =>
        {
            bool host = SetupRemoval.Claimed(worldPath) && SetupRemoval.HasServer(worldPath) &&
                !SetupRemoval.Removed(worldPath, false) && !SetupRemoval.Removed(worldPath, true) && !SetupRemoval.DatabaseRemoved(worldPath);
            if (host && !world.ClientInstalled)
            {
                Status.Text = "Repairing hosted clientâ€¦";
                await world.InstallClient(lifetime.Token);
                Status.Text = "";
            }
            if (host && !world.Ready)
            {
                if (!File.Exists(Path.Combine(worldPath, "login.dat")) || !File.Exists(Path.Combine(worldPath, "player.store")) ||
                    !world.HasDatabase)
                    throw new IOException("Restore the existing worldâ€™s database and login files before repairing its server.");
                Status.Text = "Repairing hosted installationâ€¦";
                await InstallWorldAt(worldPath);
            }
            if (host && world.Ready && world.LocalSettings != null && !world.Running)
                await world.ApplyClientSettings(lifetime.Token);
            if (SetupRemoval.Claimed(connectionFolder) && !SetupRemoval.Removed(connectionFolder, false) &&
                (File.Exists(connectionFile) || File.Exists(Path.Combine(connectionFolder, "client-installed"))) &&
                (!host || !Path.GetFullPath(connectionFolder).Equals(Path.GetFullPath(worldPath), StringComparison.OrdinalIgnoreCase)))
            {
                var client = new PlayerWorld(connectionFolder, installation, new Progress<string>(m => JoinStatus.Text = m));
                if (!client.ClientInstalled) { JoinStatus.Text = "Repairing clientâ€¦"; await InstallClientAt(connectionFolder); }
            }
        });
    }

    internal bool HasSavedPassword(string username) => world != null && world.HasPassword(username);
    internal string? ReadSavedPassword(string username) => world.RevealPassword(username);
    void ConcealPasswords()
    {
        foreach (var field in AccountList.GetVisualDescendants().OfType<AccountPasswordField>()) field.Conceal();
    }

    static ServerInstallation InstallationFor(string folder, ServerInstallation fallback)
    {
        var local = new ServerInstallation(Path.Combine(Path.GetFullPath(folder), "server"));
        if (File.Exists(Path.Combine(folder, "server", "active.json")) || SetupRemoval.Removed(folder, true) || ServerInstallation.LooseServer(folder) != null || !File.Exists(Path.Combine(folder, ".evesharper-world")) || fallback.Read() == null) return local;
        return fallback;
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
        string? address = preferences.Get(worldKey + "interface") ?? saved?.Address;
        bool found = address != null && interfaces.Contains(address);
        bool enabled = preferences.GetBool(worldKey + "sharing", saved?.Address != null);
        loadingPreferences = true;
        try
        {
            // A missing saved interface must never silently become another adapter.
            ShareInterface.SelectedItem = found ? address : address == null && !enabled ? interfaces.FirstOrDefault() : null;
            sharingCertPath = preferences.Get(worldKey + "certificate") ?? saved?.CertificateFile;
            sharingKeyPath = preferences.Get(worldKey + "key") ?? saved?.KeyFile;
            ShareTls.IsChecked = preferences.GetBool(worldKey + "tls", saved?.RequireTls == true);
            ShareWorld.IsChecked = enabled;
        }
        finally { loadingPreferences = false; }
        ShowSharingFiles();
    }

    void ShowSharingFiles()
    {
        ShareCertificate.Content = sharingCertPath == null ? "Choose certificate fileâ€¦" : $"Certificate Â· {Path.GetFileName(sharingCertPath)}";
        ShareKey.Content = sharingKeyPath == null ? "Choose private key fileâ€¦" : $"Private key Â· {Path.GetFileName(sharingKeyPath)}";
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
        rosterRead = RefreshRoster(world, select);
    }

    async Task RefreshRoster(PlayerWorld target, string? select)
    {
        try
        {
            EmptyAccounts.Text = "Reading accountsâ€¦";
            var accounts = await Task.Run(() => target.ReadRoster(lifetime.Token), lifetime.Token);
            if (target != world) return;
            SetRoster(accounts, select);
            AccountStatus.Text = world.Running ? "Stop the world to create an account or import characters." :
                accounts.Any(a => a.Characters == null) ? "Update the server to see the characters on each account." :
                accounts.Length == 0 ? "Create your first account to play in this world." : "Select an account to import characters into it.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (target != world) return;
            EmptyAccounts.Text = "Account list unavailable.";
            AccountStatus.Text = ex.Message;
        }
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
            await target.CreateAccount(login, password, lifetime.Token);
        });
        form.RememberUsername(preferences.Get(draft), value => Remember(draft, value));
        if (!await ShowSheet(form, "Create account")) return;
        Remember(draft, "");
        BeginRosterRead(form.Login);
        await rosterRead;
        UpdateButtons();
    }

    async void ImportAccountsClick(object? sender, RoutedEventArgs e)
    {
        if (importer != null) return;
        importer = new EveSharper.Transfer.MainWindow();
        AccountSelected(null, null);
        try { await ShowSheet(importer, "Import characters"); }
        finally
        {
            bool changed = importer.ImportAttempted;
            importer = null;
            if (changed) BeginRosterRead();
        }
    }

    void PageClick(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/EveSharper/EveSharper-Launcher") { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = JoinStatus.Text = SettingsStatus.Text = error.Message; }
    }
}
