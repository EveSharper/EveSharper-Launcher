using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace EveSharper.Launcher;

internal sealed class RetirePilotSheet : Sheet
{
    internal RetirePilotSheet(string account, string pilot)
    {
        var open = new Button { Content = "Open EVE", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0) };
        open.Click += (_, _) => Close(true);
        Content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = $"Sign in as {account}. At character selection, choose {pilot} and start the biomass timer.",
                    TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "You can cancel during the waiting period. When it ends, confirm the character’s retirement in EVE.",
                    Foreground = Brush.Parse("#B8C6D0"), TextWrapping = TextWrapping.Wrap },
                open
            }
        };
    }
}
