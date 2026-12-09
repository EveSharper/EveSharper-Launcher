using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace EveSharper.Launcher;

internal sealed class MessageSheet : Sheet { }

internal static class Dialogs
{
    public static Task<bool> Confirm(Shell owner, string title, string message, string acceptLabel = "OK") => Show(owner, title, message, null, true, acceptLabel);
    public static Task Alert(Shell owner, string title, string message) => Show(owner, title, message, null, false);
    public static async Task<string?> Prompt(Shell owner, string title, string message)
    {
        var input = new TextBox();
        return await Show(owner, title, message, input, true) ? input.Text?.Trim() : null;
    }
    static Task<bool> Show(Shell owner, string title, string message, TextBox? input, bool canCancel, string acceptLabel = "OK")
    {
        var panel = new StackPanel { Spacing = 14 };
        var dialog = new MessageSheet { Content = panel };
        panel.Children.Add(new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (input != null) panel.Children.Add(input);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (canCancel)
        {
            var cancel = new Button { Content = "Cancel" };
            cancel.Click += (_, _) => dialog.Close(false);
            actions.Children.Add(cancel);
        }
        var accept = new Button { Content = acceptLabel };
        accept.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(accept);
        panel.Children.Add(actions);
        return owner.ShowSheet(dialog, title);
    }
}
