using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace EveSharper.Launcher;

public partial class Shell : Window
{
    readonly ServerFeed feed = ServerFeed.Installed();
    readonly CancellationTokenSource lifetime = new();
    Version? available;

    public Shell()
    {
        InitializeComponent();
        Closed += (_, _) => lifetime.Cancel();
    }

    async void ReleaseClick(object sender, RoutedEventArgs args)
    {
        ReleaseButton.IsEnabled = false;
        try
        {
            if (available == null)
            {
                Status.Text = "Checking public server releases…";
                available = await feed.Latest(lifetime.Token);
                if (available == null)
                {
                    Status.Text = "The first public server build is pending.";
                    return;
                }
                if (!feed.TrustConfigured)
                {
                    Status.Text = $"Server {available} is published. Update the launcher to verify downloads.";
                    available = null;
                    return;
                }
                Status.Text = $"Server {available} is available for Windows x64.";
                ReleaseButton.Content = "Download server ZIP";
                return;
            }
            var picker = new SaveFileDialog { FileName = ServerFeed.Filename(available), Filter = "ZIP archive (*.zip)|*.zip" };
            if (picker.ShowDialog(this) != true) return;
            if (File.Exists(picker.FileName))
            {
                Status.Text = "Choose a new filename to keep the existing download.";
                return;
            }
            Status.Text = $"Downloading and verifying server {available}…";
            await feed.Download(available, picker.FileName, lifetime.Token);
            Status.Text = $"Verified server {available}. Saved to {picker.FileName}";
            available = null;
            ReleaseButton.Content = "Check for server build";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { Status.Text = error.Message; }
        finally { ReleaseButton.IsEnabled = true; }
    }

    void TransferClick(object sender, RoutedEventArgs args) =>
        new EveSharper.Transfer.MainWindow { Owner = this }.ShowDialog();

    void PageClick(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo(feed.ReleasePage) { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = error.Message; }
    }
}
