using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace EveSharper.Launcher;

public partial class Shell
{
    readonly LauncherPreferences preferences;
    readonly DispatcherTimer preferenceTimer = new() { Interval = TimeSpan.FromMilliseconds(225) };
    bool preferencesReady, loadingPreferences, discardUnsaved;
    string hostPreferencePath = "", worldKey = "";
    string legacyEndpoint = "";
    bool legacyRequireTls = true;

    void Remember(string key, string? value)
    {
        if (!preferencesReady || loadingPreferences || updatingSettings) return;
        preferences.Set(key, value ?? "");
        preferenceTimer.Stop();
        preferenceTimer.Start();
    }
    void Remember(string key, bool value) => Remember(key, value.ToString());

    void BindPreferences(Connection previous)
    {
        legacyEndpoint = LauncherPreferences.Endpoint(previous.Address, previous.Port.ToString());
        legacyRequireTls = previous.RequireTls != false;
        JoinTls.IsChecked = PreferredJoinTls();
        HostDestination.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Remember("host.folder", HostDestination.Text); };
        JoinDestination.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Remember("join.folder", JoinDestination.Text); };
        ServerAddress.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) EndpointEdited("join.address", ServerAddress.Text); };
        ServerPort.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) EndpointEdited("join.port", ServerPort.Text); };
        JoinTls.IsCheckedChanged += (_, _) => Remember(LauncherPreferences.Endpoint(ServerAddress.Text, ServerPort.Text), JoinTls.IsChecked != false);
        ShareInterface.SelectionChanged += (_, _) => { if (ShareInterface.SelectedItem is string ip) Remember(worldKey + "interface", ip); };
        ShareWorld.IsCheckedChanged += (_, _) =>
        {
            Remember(worldKey + "sharing", ShareWorld.IsChecked == true);
            if (ShareWorld.IsChecked == true && ShareInterface.SelectedItem is string ip) Remember(worldKey + "interface", ip);
        };
        ShareTls.IsCheckedChanged += (_, _) => Remember(worldKey + "tls", ShareTls.IsChecked == true);
        DockerDatabase.IsCheckedChanged += (_, _) => { if (DockerDatabase.IsChecked == true) Remember("install.database", "docker"); };
        PortableDatabase.IsCheckedChanged += (_, _) => { if (PortableDatabase.IsChecked == true) Remember("install.database", "portable"); };
        preferenceTimer.Tick += async (_, _) =>
        {
            preferenceTimer.Stop();
            try { await preferences.FlushAsync(); }
            catch (Exception ex) { if (!closing) SettingsStatus.Text = Status.Text = JoinStatus.Text = "Could not save launcher settings: " + ex.Message; }
        };
        preferencesReady = true;
        // Preserve the last installed connection's selection even after that legacy file is updated.
        if (!string.IsNullOrWhiteSpace(previous.Address) && preferences.Get(legacyEndpoint) == null)
            Remember(legacyEndpoint, legacyRequireTls);
        if (preferences.ReadError is { } error) SettingsStatus.Text = "Could not read launcher settings: " + error;
    }

    bool PreferredJoinTls()
    {
        var key = LauncherPreferences.Endpoint(ServerAddress.Text, ServerPort.Text);
        return preferences.GetBool(key, key != legacyEndpoint || legacyRequireTls);
    }
    void EndpointEdited(string key, string? value)
    {
        Remember(key, value);
        // Plaintext is a choice for a particular address and port.
        loadingPreferences = true;
        try { JoinTls.IsChecked = PreferredJoinTls(); }
        finally { loadingPreferences = false; }
    }

    void SelectHostPreferences()
    {
        string target = worldPath;
        if (!hostReady && HostDestination.Text?.Trim() is { Length: > 0 } path && Path.IsPathFullyQualified(path))
        {
            try { target = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return; }
        }
        if (LauncherPreferences.World(target) == worldKey) return;
        hostPreferencePath = target;
        worldKey = LauncherPreferences.World(target);
        LoadSharing(ShareInterface.Items.OfType<string>().ToArray());
    }
}
