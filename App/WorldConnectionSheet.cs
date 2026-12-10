using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace EveSharper.Launcher;

internal sealed class WorldConnectionSheet : Sheet
{
    internal WorldConnectionLink? Selection { get; private set; }
    internal WorldConnectionSheet(Func<WorldConnectionLink,string?> savedPin)
    {
        var link = new TextBox { Watermark="Paste the evesharper:// link your host sent you",MaxLength=1024,TextWrapping=TextWrapping.Wrap,MinHeight=58 };
        var description = new TextBlock { TextWrapping=TextWrapping.Wrap };
        var use = new Button { Content="Use server",IsEnabled=false,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0) };
        use.Classes.Add("gold");
        link.TextChanged += (_,_) =>
        {
            Selection = WorldConnectionLink.Parse(link.Text ?? "");
            use.IsEnabled = Selection != null;
            if (Selection is not {} choice)
            {
                description.Text = string.IsNullOrWhiteSpace(link.Text) ? "" : "Check the connection link with your host.";
                return;
            }
            string authority = choice.Address.Contains(':') ? "["+choice.Address+"]" : choice.Address;
            description.Text = $"{authority}:{choice.Port} · "+(choice.Tls?"TLS on":"Unencrypted connection");
            if (choice.Pin != null) description.Text += $"\nServer fingerprint  {choice.Pin[..8]}…{choice.Pin[^8..]}";
            var previous=savedPin(choice);
            if (!string.IsNullOrEmpty(previous) && previous!=choice.Pin)
                description.Text += "\nUsing this link replaces the saved certificate choice for this server.";
        };
        use.Click += (_,_)=>Close(Selection!=null);
        Content=new StackPanel { Spacing=12, Children={ new TextBlock{Text="Connection link from your host"},link,description,use } };
    }
}
