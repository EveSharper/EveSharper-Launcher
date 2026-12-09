using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace EveSharper.Launcher;

public sealed class AccountPasswordField : ContentControl
{
    readonly Button cover = new() { Content = "••••••••••", Padding = new Thickness(8, 1),
        MinHeight = 24, Margin = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = new(Avalonia.Input.StandardCursorType.Hand) };
    readonly TextBox value = new() { IsReadOnly = true, MinHeight = 24, Padding = new Thickness(6, 1) };
    readonly TextBlock unavailable = new() { Text = "No local copy", Foreground = Brush.Parse("#AEBBC4"), FontSize = 12 };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(20) };

    public AccountPasswordField()
    {
        ToolTip.SetTip(unavailable, "Use your usual game password to sign in. The launcher has no copy to reveal for this Windows user.");
        AutomationProperties.SetName(cover, "Reveal saved password");
        ToolTip.SetTip(cover, "Click to reveal and select the password for copying");
        AutomationProperties.SetName(value, "Revealed password");
        ToolTip.SetTip(value, "Press Ctrl+C to copy");
        timer.Tick += (_, _) => Conceal();
        cover.Click += (_, _) =>
        {
            if (DataContext is not WorldAccount row || TopLevel.GetTopLevel(this) is not Shell shell) return;
            try
            {
                if (shell.ReadSavedPassword(row.Username) is not { } password) { Conceal(); return; }
                value.Text = password;
                Content = value;
                value.Focus();
                value.SelectAll();
                timer.Start();
            }
            catch (Exception) { Conceal(); ToolTip.SetTip(cover, "Windows could not unlock this password for the current user."); }
        };
        value.LostFocus += (_, _) => { if (Content == value) Conceal(); };
        DataContextChanged += (_, _) => Conceal();
        AttachedToVisualTree += (_, _) => Conceal();
        DetachedFromVisualTree += (_, _) => { timer.Stop(); value.Text = null; Content = null; };
    }

    internal void Conceal()
    {
        timer.Stop();
        value.Text = null;
        bool saved = false;
        if (DataContext is WorldAccount row && TopLevel.GetTopLevel(this) is Shell shell)
            try { saved = shell.HasSavedPassword(row.Username); } catch (System.IO.IOException) { }
        Content = saved ? cover : unavailable;
    }
}
