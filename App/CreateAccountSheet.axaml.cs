using Avalonia.Interactivity;

namespace EveSharper.Launcher;

public partial class CreateAccountSheet : Sheet
{
    readonly Func<string,string,Task>? create;
    bool saving;
    internal override bool CanDismiss => !saving;
    internal string Login => Username.Text?.Trim() ?? "";

    public CreateAccountSheet() => InitializeComponent();
    internal CreateAccountSheet(Func<string,string,Task> create) : this() => this.create = create;

    internal void RememberUsername(string? value, Action<string> remember)
    {
        Username.Text = value ?? "";
        Username.PropertyChanged += (_, change) =>
        {
            if (change.Property == Avalonia.Controls.TextBox.TextProperty) remember(Username.Text ?? "");
        };
    }

    async void SubmitClick(object? sender, RoutedEventArgs args)
    {
        if (saving || create == null) return;
        try
        {
            if (Password.Text != RepeatPassword.Text) throw new InvalidOperationException("The passwords don’t match.");
            saving = true;
            IsEnabled = false;
            await create(Login, Password.Text ?? "");
            Password.Text = RepeatPassword.Text = "";
            Close(true);
        }
        catch (Exception ex) { Feedback.Text = ex.Message; Feedback.IsVisible = true; }
        finally { saving = false; IsEnabled = true; }
    }
}
