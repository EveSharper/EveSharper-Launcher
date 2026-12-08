using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;

namespace EveSharper.Launcher;

internal sealed class WorldSetupDialog : Window
{
    readonly TextBox target = new(), archives = new();
    readonly TextBox portraits = new();
    readonly CheckBox trust = new() { Content = "Offer Windows trust for the local gateway certificate", Margin = new(0,12,0,4) };
    public string Folder => Path.GetFullPath(target.Text ?? "");
    public string? Archives => string.IsNullOrWhiteSpace(archives.Text) ? null : Path.GetFullPath(archives.Text);
    public bool Trust => trust.IsChecked == true;
    public bool ClientSettingsOnly { get; private set; }
    public string? Portraits => string.IsNullOrWhiteSpace(portraits.Text) ? null : Path.GetFullPath(portraits.Text);

    public WorldSetupDialog(string folder, string? source, LocalClientSettings? local, bool installed)
    {
        Title = "Set up local EVE"; Width = 620; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(24) }; Content = panel;
        void Choose(Panel parent, string label, TextBox field, string initial)
        {
            parent.Children.Add(new TextBlock { Text = label, Margin = new(0,8,0,5), TextWrapping = TextWrapping.Wrap });
            var row = new DockPanel();
            var browse = new Button { Content = "Browse…", Padding = new(10,4,10,4), Margin = new(6,0,0,0) };
            browse.Click += async (_, _) => { if (await Dialogs.OpenFolder(this, label) is { } path) field.Text = path; };
            DockPanel.SetDock(browse, Dock.Right); row.Children.Add(browse);
            field.Text = initial; field.VerticalContentAlignment = VerticalAlignment.Center; row.Children.Add(field); parent.Children.Add(row);
        }
        Choose(panel, "World folder · choose an empty folder for a new installation", target, folder);
        panel.Children.Add(new TextBlock { Margin = new(0,8), TextWrapping = TextWrapping.Wrap,
            Text = "Setup downloads the game and static data and prepares your server. Allow at least 86 GB for the game and downloads, plus space for your world." });
        var options = new StackPanel();
        panel.Children.Add(new Expander { Header = "Use existing downloads or add portraits", Content = options,
            IsExpanded = source != null, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        Choose(options, "Folder containing the client and SDE ZIPs", archives, source ?? "");
        options.Children.Add(new TextBlock { Text = "Optional agent portrait ZIP", Margin = new(0,8,0,5) });
        var imageRow = new DockPanel();
        var imageBrowse = new Button { Content = "Browse…", Padding = new(10,4,10,4), Margin = new(6,0,0,0) };
        imageBrowse.Click += async (_, _) => { if (await Dialogs.OpenFile(this, "Portrait pack", "*.zip") is { } path) portraits.Text = path; };
        DockPanel.SetDock(imageBrowse,Dock.Right); imageRow.Children.Add(imageBrowse); imageRow.Children.Add(portraits);
        options.Children.Add(imageRow);
        if (!installed)
            panel.Children.Add(new TextBlock { Text = "The selected server package supplies the client connection settings.", TextWrapping = TextWrapping.Wrap });
        else if (local == null)
        {
            panel.Children.Add(trust);
            panel.Children.Add(new TextBlock { Text = "Windows certificate trust applies only to a TLS server package.", TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            panel.Children.Add(new TextBlock { Margin = new(0,12,0,4), TextWrapping = TextWrapping.Wrap,
                Text = $"Managed client settings · Server {LocalClientSettings.LocalServer} · {local.CryptoPack}\nLocal chat uses no certificate. Automatic crash uploads are disabled in client preferences." });
            var apply = new Button { Content = "Apply client settings only", HorizontalAlignment = HorizontalAlignment.Left, Padding = new(10,4,10,4) };
            apply.Click += async (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(target.Text) || !Directory.Exists(target.Text))
                { await Dialogs.Alert(this, Title!, "Choose an existing world folder."); return; }
                ClientSettingsOnly = true;
                Close(true);
            };
            panel.Children.Add(apply);
        }
        var install = new Button { Content = "Install", HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0,16,0,0), Padding = new(14,6,14,6) };
        install.Click += async (_, _) =>
        {
            try { if (string.IsNullOrWhiteSpace(target.Text) || (Archives != null && !Directory.Exists(Archives))) throw new IOException("Choose a valid folder.");
                PlayerWorld.Claim(Folder);
                PlayerAssets.CheckInstallSpace(Folder, Archives);
                Close(true); }
            catch (Exception ex) { await Dialogs.Alert(this, Title!, ex.Message); }
        };
        panel.Children.Add(install);
    }
}
