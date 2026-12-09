using Avalonia.Controls;
using Avalonia.Interactivity;
using static EveSharper.Launcher.SetupRemoval;

namespace EveSharper.Launcher;

public partial class RemoveSetupSheet : Sheet
{
    internal Parts Selection => (ClientChoice.IsChecked == true ? Parts.Client : Parts.None) |
        (ServerChoice.IsChecked == true ? Parts.Server : Parts.None) | (DatabaseChoice.IsChecked == true ? Parts.Database : Parts.None);
    readonly bool hosted, docker;

    public RemoveSetupSheet() => InitializeComponent();

    internal RemoveSetupSheet(string folder, Parts available, Parts pending, bool hosted, bool docker) : this()
    {
        this.hosted = hosted;
        this.docker = docker;
        FolderLabel.Text = folder;
        if (pending != Parts.None) Instructions.Text = "Confirm the same components to finish the interrupted removal.";
        void Configure(CheckBox box, Parts component)
        {
            box.IsEnabled = pending == Parts.None && available.HasFlag(component);
            box.IsChecked = pending.HasFlag(component);
        }
        Configure(ClientChoice, Parts.Client);
        Configure(ServerChoice, Parts.Server);
        Configure(DatabaseChoice, Parts.Database);
        Refresh();
    }

    void ChoiceChanged(object? sender, RoutedEventArgs e)
    {
        if (Submit == null) return;
        Confirmation.Text = "";
        Refresh();
    }
    void ConfirmationChanged(object? sender, TextChangedEventArgs e) => Refresh();
    bool Confirmed => Selection != Parts.None && Confirmation.Text == "REMOVE";
    void Refresh()
    {
        if (Submit == null) return;
        Submit.IsEnabled = Confirmed;
        Warning.Text = Selection.HasFlag(Parts.Database) ? "Removing the database removes this world’s accounts, characters and progress." :
            !hosted ? "Connect can remove the local client. The server and database belong to the host." :
            docker ? "Docker manages this world’s database volume separately." :
            Selection.HasFlag(Parts.Client) ? "Any play mode using this client folder will need to reinstall the game." :
            Selection.HasFlag(Parts.Server) ? "Your world’s database and characters will be kept." : "";
        Warning.IsVisible = !string.IsNullOrEmpty(Warning.Text);
    }
    void Accept(object? sender, RoutedEventArgs e) { if (Confirmed) Close(true); }
}
