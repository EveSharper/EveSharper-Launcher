using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace EveSharper.Launcher;

public partial class Shell : Window
{
    readonly ServerFeed feed = ServerFeed.Installed();
    readonly ServerInstallation installation = ServerInstallation.ForCurrentUser();
    readonly CancellationTokenSource lifetime = new();
    Version? available;
    Version? installed;
    bool busy;

    public Shell()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += (_, _) => lifetime.Cancel();
    }

    async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        await Run(Refresh);
    }

    async Task Refresh()
    {
        available = null;
        installed = installation.Read()?.Version;
        Status.Text = "Checking for server updates…";
        var latest = await feed.Latest(lifetime.Token);
        if (latest == null)
            Status.Text = installed == null ? "The first public server build is pending." : $"Server {installed} is installed. No stable release is listed.";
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
        ReleaseButton.IsEnabled = SaveButton.IsEnabled = false;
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
                installed == null ? "Install server" : available > installed ? "Update" : "Check again";
            SaveButton.Visibility = available == null ? Visibility.Collapsed : Visibility.Visible;
            ReleaseButton.IsEnabled = SaveButton.IsEnabled = true;
            busy = false;
        }
    }

    async void ReleaseClick(object sender, RoutedEventArgs args)
    {
        var version = available;
        if (version == null || installed >= version) { await Run(Refresh); return; }
        await Run(async () =>
        {
            Status.Text = $"Installing server {version}…";
            await installation.Install(feed, version, lifetime.Token);
            installed = installation.Read()!.Version;
            Status.Text = $"Server {installed} is installed.";
        });
    }

    async void SaveClick(object sender, RoutedEventArgs args)
    {
        if (available is not { } version) return;
        var picker = new SaveFileDialog { FileName = ServerFeed.Filename(version), Filter = "ZIP archive (*.zip)|*.zip" };
        if (picker.ShowDialog(this) != true) return;
        if (File.Exists(picker.FileName)) { Status.Text = "Choose a new filename to keep the existing download."; return; }
        await Run(async () =>
        {
            Status.Text = $"Downloading and verifying server {version}…";
            await feed.Download(version, picker.FileName, lifetime.Token);
            Status.Text = $"Verified server {version}. Saved to {picker.FileName}";
        });
    }

    void TransferClick(object sender, RoutedEventArgs args) =>
        new EveSharper.Transfer.MainWindow { Owner = this }.ShowDialog();

    void PageClick(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo(feed.ReleasePage) { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = error.Message; }
    }
}
