using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace EveSharper.Transfer;

internal sealed record PickerEntry(string Path,string Name,bool IsFolder)
{
    public string Icon => IsFolder ? "▸" : "·";
    public string Kind {
        get {
            if(IsFolder)return "Folder";
            string extension=System.IO.Path.GetExtension(Name).TrimStart('.');
            return extension.Length==0?"File":extension.ToUpperInvariant();
        }
    }
}

public partial class InputPicker : Window
{
    CancellationTokenSource? loading;
    internal string CurrentFolder {get;private set;}="";
    internal string[] SelectedPaths {get;private set;}=[];

    public InputPicker() : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) { }

    internal InputPicker(string initial)
    {
        InitializeComponent();
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places=new List<PickerEntry> {
            new(home,"Home",true),
            new(Path.Combine(home,"Downloads"),"Downloads",true),
            new(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"Desktop",true),
            new(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"Documents",true)
        };
        Places.ItemsSource=places.Where(p=>Directory.Exists(p.Path))
            .Concat(Directory.GetLogicalDrives().Select(d=>new PickerEntry(d,d,true)))
            .DistinctBy(p=>p.Path,StringComparer.OrdinalIgnoreCase).ToList();
        AddHandler(KeyDownEvent, PickerKeyDown, RoutingStrategies.Tunnel);
        Opened+=async (_,_)=>await Navigate(initial);
        Closed+=(_,_)=>loading?.Cancel();
    }

    static List<PickerEntry> ListFolder(string folder,CancellationToken token)
    {
        var entries=new List<PickerEntry>();
        foreach(var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()) {
            token.ThrowIfCancellationRequested();
            entries.Add(new(entry.FullName,entry.Name,entry is DirectoryInfo));
        }
        return entries.OrderByDescending(e=>e.IsFolder).ThenBy(e=>e.Name,StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal async Task Navigate(string folder)
    {
        loading?.Cancel();
        using var op=new CancellationTokenSource();
        loading=op;
        Entries.IsEnabled=false; Accept.IsEnabled=false;
        Status.Text="Opening folder…";
        try {
            string target=Path.GetFullPath(folder);
            var contents=await Task.Run(()=>ListFolder(target,op.Token),op.Token);
            op.Token.ThrowIfCancellationRequested();
            CurrentFolder=target;
            Address.Text=target;
            Entries.ItemsSource=contents;
            Entries.SelectedItems.Clear();
            ShowSelection();
        } catch(OperationCanceledException) when(op.IsCancellationRequested) { }
        catch(Exception ex) when(IsPathError(ex)) {
            if(!op.IsCancellationRequested)Status.Text=ex.Message;
        } finally {
            if(loading==op) {
                loading=null;
                Entries.IsEnabled=true;Accept.IsEnabled=CurrentFolder.Length>0;
                UpButton.IsEnabled=CurrentFolder.Length>0 && Directory.GetParent(CurrentFolder)!=null;
            }
        }
    }

    static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    void ShowSelection()
    {
        Status.Text=Entries.SelectedItems.Count switch {
            0 => "Current folder · "+CurrentFolder,
            1 => ((PickerEntry)Entries.SelectedItems[0]!).Name,
            int count => $"{count} selected"
        };
    }
    void SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(loading!=null)return;
        Address.Text=CurrentFolder;
        ShowSelection();
    }
    async void PlaceClick(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is PickerEntry place) await Navigate(place.Path);
    }
    async Task Up()
    {
        if(CurrentFolder.Length>0 && Directory.GetParent(CurrentFolder) is DirectoryInfo parent)
            await Navigate(parent.FullName);
    }
    async void UpClick(object sender,RoutedEventArgs e)=>await Up();
    async void EntryDoubleClick(object sender,TappedEventArgs e)
    {
        if (e.Source is not Control control) return;
        var row = control as DataGridRow ?? control.FindAncestorOfType<DataGridRow>();
        if (row?.DataContext is not PickerEntry entry) return;
        e.Handled=true;
        if(entry.IsFolder)await Navigate(entry.Path);
        else Confirm([entry.Path]);
    }

    string TypedPath()
    {
        string path=(Address.Text ?? "").Trim().Trim('"');
        if(path.Length==0) throw new IOException("Enter a folder or file path.");
        return Path.GetFullPath(path,CurrentFolder.Length==0?Environment.CurrentDirectory:CurrentFolder);
    }
    void Confirm(string[] paths)
    {
        foreach(string path in paths)
            if(!File.Exists(path) && !Directory.Exists(path)) {
                Status.Text="Cannot find "+path;return;
            }
        SelectedPaths=paths;
        Close(true);
    }
    void Choose()
    {
        if(loading!=null)return;
        try {
            if(!string.Equals(Address.Text,CurrentFolder,StringComparison.OrdinalIgnoreCase)) {
                Confirm([TypedPath()]);return;
            }
            var paths=Entries.SelectedItems.Cast<PickerEntry>().Select(item=>item.Path).ToArray();
            Confirm(paths.Length>0?paths:[CurrentFolder]);
        } catch(Exception ex) when(IsPathError(ex)) {Status.Text=ex.Message;}
    }
    void CancelClick(object sender, RoutedEventArgs e) => Close(false);
    void AcceptClick(object sender,RoutedEventArgs e)=>Choose();
    async void AddressKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter)return;
        e.Handled=true;
        try {
            string path=TypedPath();
            if(File.Exists(path))Confirm([path]);
            else {await Navigate(path);Entries.Focus();}
        } catch(Exception ex) when(IsPathError(ex)) {Status.Text=ex.Message;}
    }
    async void PickerKeyDown(object? sender,KeyEventArgs e)
    {
        var mods=e.KeyModifiers;
        if(e.Key==Key.L && mods==KeyModifiers.Control) {
            e.Handled=true;Address.Focus();Address.SelectAll();
        } else if(e.Key==Key.Up && mods==KeyModifiers.Alt) {
            e.Handled=true;await Up();
        } else if(e.Key==Key.Enter && Entries.IsKeyboardFocusWithin) {
            e.Handled=true;Choose();
        }
    }
}

