using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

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

    readonly ServerFeed feed = ServerFeed.Installed();
    readonly ServerInstallation installation = ServerInstallation.ForCurrentUser();
    readonly CancellationTokenSource lifetime = new();
    Version? available;
    Version? installed;
    bool busy;
    string? packagePath, archives;
    string worldPath;
    PlayerWorld world;
    readonly IProgress<string> progress;
    static string SettingsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "world-path.txt");

    public Shell()
    {
        InitializeComponent();
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string? Argument(string key) { int i = Array.IndexOf(arguments, key); return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : null; }
        if (Argument("--server-root") is { } isolatedServer) installation = new ServerInstallation(Path.GetFullPath(isolatedServer));
        worldPath = Argument("--world") ?? (File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : Path.Combine(Path.GetDirectoryName(SettingsFile)!, "World"));
        archives = Argument("--archives");
        packagePath = Argument("--package");
        string beside = Path.Combine(AppContext.BaseDirectory, "server");
        if (packagePath == null && Directory.Exists(beside) &&
            Directory.EnumerateFiles(beside, "EveSharper-Server-*-win-x64.zip").Take(2).ToArray() is [var bundled])
            packagePath = bundled;
        progress = new StatusProgress(this);
        world = new PlayerWorld(worldPath, installation, progress);
        Opened += OnLoaded;
        Closing += async (_, e) =>
        {
            if (!world.Running) return;
            e.Cancel = true;
            if (await Dialogs.Confirm(this, "EveSharper", "Stop your local server and close the launcher?"))
            {
                try { await world.Stop(); Close(); } catch (Exception error) { Status.Text = error.Message; }
            }
        };
        Closed += (_, _) => lifetime.Cancel();
    }

    async void OnLoaded(object? sender, EventArgs args)
    {
        Opened -= OnLoaded;
        await Run(Refresh);
    }

    async Task Refresh()
    {
        available = null;
        if (!PlayerWorld.SupportsLocalPlay) { Status.Text = PlayerWorld.PlatformNotice; return; }
        installed = installation.Read()?.Version;
        Status.Text = "Checking for server updates…";
        var latest = packagePath == null ? await feed.Latest(lifetime.Token) : feed.OpenLocal(packagePath).Version;
        if (latest == null)
            Status.Text = installed == null ? "Waiting for the first public server package. Check again once the team publishes it." : $"Server {installed} is installed. No stable release is listed.";
        else if (!feed.TrustConfigured)
            Status.Text = $"Server {latest} is published. Update the launcher to verify downloads.";
        else
        {
            available = latest;
            Status.Text = installed == null ? $"Server {latest} is ready to install." :
                latest > installed ? $"Server {latest} is available. You have {installed}." : $"Server {installed} is up to date.";
        }
    }

    async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        ReleaseButton.IsEnabled = SaveButton.IsEnabled = LocalButton.IsEnabled = GameButton.IsEnabled = TransferButton.IsEnabled = false;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status.Text = installed == null ? error.Message : $"Installed server {installed}. {error.Message}";
        }
        finally
        {
            ReleaseButton.Content = available == null ? "Check again" :
                installed != null && available > installed ? "Update" : "Check again";
            SaveButton.IsVisible = available != null && packagePath == null;
            ReleaseButton.IsEnabled = SaveButton.IsEnabled = LocalButton.IsEnabled = GameButton.IsEnabled = TransferButton.IsEnabled = true;
            bool ready = false;
            try { ready = PlayerWorld.SupportsLocalPlay && world.Ready; } catch (Exception ex) { Status.Text = ex.Message; }
            GameButton.Content = ready || !PlayerWorld.SupportsLocalPlay ? "Play" : "Install";
            GameButton.IsEnabled = PlayerWorld.SupportsLocalPlay && (ready || installed != null || available != null);
            LoginButton.IsVisible = ready;
            SettingsButton.IsVisible = ready && !world.Running;
            StopButton.IsVisible = world.Running;
            MarketButton.IsVisible = ready && !world.Running;
            ReleaseButton.IsEnabled = LocalButton.IsEnabled = PlayerWorld.SupportsLocalPlay && !world.Running;
            busy = false;
        }
    }

    async void ReleaseClick(object sender, RoutedEventArgs args)
    {
        var version = available;
        if (version == null || installed == null || installed >= version) { await Run(Refresh); return; }
        await Run(async () =>
        {
            Status.Text = $"Installing server {version}…";
            await InstallSelected(version);
            installed = installation.Read()!.Version;
            Status.Text = $"Server {installed} is installed.";
        });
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
            try { await world.Prepare(archives,false,lifetime.Token); }
            catch { installation.RestoreAfterFailedSetup(previous!,current); throw; }
        }
        installed = current.Version;
    }

    async void LocalClick(object sender, RoutedEventArgs args)
    {
        var file = await Dialogs.OpenFile(this, "Signed server package", "EveSharper-Server-*-win-x64.zip");
        if (file == null) return;
        await Run(async () => { var local = feed.OpenLocal(file); packagePath = file;
            await InstallSelected(local.Version); await Refresh(); });
    }

    async void GameClick(object sender, RoutedEventArgs args)
    {
        await Run(async () =>
        {
            if (world.Ready)
            {
                Status.Text = "Starting your local world…";
                await world.Start(true, lifetime.Token);
                Status.Text = "Local world is running. EVE is open.";
                return;
            }
            await SetupWorld();
        });
    }

    async void SettingsClick(object sender, RoutedEventArgs args) => await Run(SetupWorld);

    async Task SetupWorld()
    {
        if (installation.Read() == null && available == null) throw new InvalidOperationException("A published server package is required for installation.");
        var dialog = new WorldSetupDialog(worldPath, archives, world.LocalSettings, installation.Read() != null);
        if (!await dialog.ShowDialog<bool>(this)) return;
        if (dialog.ClientSettingsOnly)
        {
            var target = new PlayerWorld(dialog.Folder, installation, progress);
            await target.ApplyClientSettings(dialog.Archives, lifetime.Token);
            Status.Text = $"Client settings applied to {dialog.Folder}.";
            return;
        }
        if (installation.Read() == null)
        {
            Status.Text = $"Installing verified server {available}…";
            await InstallSelected(available!);
        }
        worldPath = dialog.Folder; archives = dialog.Archives;
        world = new PlayerWorld(worldPath, installation, progress);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, worldPath);
        await world.Prepare(archives, dialog.Trust, lifetime.Token, dialog.Portraits);
        Status.Text = "Your local world is ready. Open Login details for your pilot account.";
    }

    async void LoginClick(object sender, RoutedEventArgs args) =>
        await Dialogs.Alert(this, "Local EVE login", $"Username   pilot\nPassword   {world.LoginPassword}");

    async void StopClick(object sender, RoutedEventArgs args) =>
        await Run(async () => { await world.Stop(); Status.Text = "Local server stopped."; });

    async void MarketClick(object sender, RoutedEventArgs args)
    {
        if (busy || !await Dialogs.Confirm(this, "Starter market", "Place a one-time supply of Tritanium, Pyerite and Ibis sell orders at Jita IV – Moon 4? These use the local player market.")) return;
        await Run(async () => { Status.Text = "Seeding the starter market…"; Status.Text = await world.SeedMarket(lifetime.Token); });
    }

    async void SaveClick(object sender, RoutedEventArgs args)
    {
        if (available is not { } version) return;
        var file = await Dialogs.SaveZip(this, ServerFeed.Filename(version));
        if (file == null) return;
        if (File.Exists(file)) { Status.Text = "Choose a new filename to keep the existing download."; return; }
        await Run(async () =>
        {
            Status.Text = $"Downloading and verifying server {version}…";
            await feed.Download(version, file, lifetime.Token);
            Status.Text = $"Verified server {version}. Saved to {file}";
        });
    }

    async void TransferClick(object sender, RoutedEventArgs args)
    {
        var window = new EveSharper.Transfer.MainWindow();
        if (PlayerWorld.SupportsLocalPlay && world.Ready && !world.Running) window.ImportPilot = world.Import;
        await window.ShowDialog(this);
    }

    void PageClick(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo(feed.ReleasePage) { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = error.Message; }
    }
}
