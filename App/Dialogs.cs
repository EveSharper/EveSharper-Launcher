using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace EveSharper.Launcher;

internal static class Dialogs
{
    public static async Task<string?> OpenFile(Window owner, string title, string pattern)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = title, FileTypeFilter = [new FilePickerFileType(title) { Patterns = [pattern] }]
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> OpenFolder(Window owner, string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> SaveZip(Window owner, string filename)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
            Title = "Save server ZIP", SuggestedFileName = filename, DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("ZIP archive") { Patterns = ["*.zip"] }]
        });
        return file?.TryGetLocalPath();
    }

    public static Task<bool> Confirm(Window owner, string title, string message) =>
        Show(owner, title, message, null, true);

    public static Task Alert(Window owner, string title, string message) =>
        Show(owner, title, message, null, false);

    public static async Task<string?> Prompt(Window owner, string title, string message)
    {
        var input = new TextBox();
        return await Show(owner, title, message, input, true) ? input.Text?.Trim() : null;
    }

    static Task<bool> Show(Window owner, string title, string message, TextBox? input, bool canCancel)
    {
        var panel = new StackPanel { Margin = new Thickness(22), Spacing = 14 };
        var dialog = new Window {
            Title = title, Content = panel, Width = 440, SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        panel.Children.Add(new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (input != null) { panel.Children.Add(input); dialog.Opened += (_, _) => input.Focus(); }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (canCancel)
        {
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            cancel.Click += (_, _) => dialog.Close(false);
            actions.Children.Add(cancel);
        }
        var accept = new Button { Content = "OK", IsDefault = true };
        accept.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(accept);
        panel.Children.Add(actions);
        return dialog.ShowDialog<bool>(owner);
    }
}
