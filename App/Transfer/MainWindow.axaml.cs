using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using EveSharper.Launcher;

namespace EveSharper.Transfer;

internal sealed class Choice(Source source,Login login, Pilot? pilot) : INotifyPropertyChanged
{
    public Source Source {get;}=source;
    public string SourceName => Source.Label;
    public Login Login { get; }=login;
    public Pilot? Pilot { get; }=pilot;
    public bool? Checked {get; private set;}=false;
    public bool Enabled => Login.Pilots.Count>0;
    public Thickness Indent => new(Pilot==null?10:38,0,0,0);
    public FontWeight Weight => Pilot==null?FontWeight.SemiBold:FontWeight.Normal;
    public string Detail => Pilot==null ? $"{Login.Pilots.Count} character{(Login.Pilots.Count==1?"":"s")}" : Pilot.Id.ToString();
    public string AccessibleName => Pilot?.Name ?? Login.Username;
    public string IdText => Pilot?.Id.ToString() ?? "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(bool? value) {Checked=value; PropertyChanged?.Invoke(this,new(nameof(Checked)));}
}

public partial class MainWindow : Sheet
{
    readonly List<Choice> rows=[];
    CancellationTokenSource? active;
    bool busy, reviewing;
    readonly ProbeOptions? options;
    internal RetailImport RetailService { get; set; } = RetailImport.Installed();
    string? browseFolder;
    internal ImportPreview? Prepared { get; private set; }
    internal Func<string,CancellationToken,Task>? ImportPilot { get; private set; }
    internal Action? RequestAccount { get; set; }
    internal bool HasPreview => ReviewFooter.IsVisible;
    internal override bool CanDismiss => !committing;
    bool committing;
    internal bool ImportAttempted { get; private set; }
    string? destination;
    internal void SetDestination(string? login, Func<string,CancellationToken,Task>? import)
    {
        destination = login;
        TitleText.IsVisible = login != null;
        TitleText.Text = $"Destination account · {login}";
        ImportPilot = import;
        ImportButton.IsVisible = reviewing && (import != null || RequestAccount != null);
        ImportButton.Content = import == null ? "Create account to import" : "Import to account";
        UpdateFooter();
    }
    Shell Owner => (Shell)TopLevel.GetTopLevel(this)!;
    internal IReadOnlyList<Choice> Choices => rows;
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, Dropped);
        DetachedFromVisualTree += (_, _) => active?.Cancel();
        Retail.IsEnabled = PlayerWorld.SupportsLocalPlay;
        if (!Retail.IsEnabled) ToolTip.SetTip(Retail, "Retail sign-in requires the Windows x64 EveConsole helper.");
    }
    internal MainWindow(ProbeOptions? options):this() {this.options=options;}
    CancellationTokenSource Begin()
    {
        active?.Cancel();
        active=new(); busy=true; Prepared=null; reviewing=false;
        RowsVisible(false); Footer.Text="Reading character data…"; Action.IsEnabled=false; Action.Content="Preview selected";
        SetNotes("");
        SelectionTools.IsVisible = false;
        return active;
    }
    void End(CancellationTokenSource op)
    {
        if (active==op) {active=null; busy=false; UpdateFooter();}
        op.Dispose();
    }
    void RowsVisible(bool show)
    {
        ImportButton.IsVisible = reviewing && (ImportPilot != null || RequestAccount != null);
        ReviewFooter.IsVisible = show;
        if (TopLevel.GetTopLevel(this) is Shell shell) shell.SizeSheet(this);
        EmptyBox.IsVisible = !show;
        TableHost.IsVisible = show;
        TableHost.Content = null;
        TableHost.ContentTemplate = show ? (Avalonia.Controls.Templates.IDataTemplate)Resources[reviewing ? "PreviewTable" : "SourceTable"]! : null;
        if (show) TableHost.Content = reviewing ? Prepared?.Pilots : rows;
    }
    void ErrorState(Exception ex)
    {
        rows.Clear(); Prepared=null; reviewing=false;
        EmptyText.Text=ex.Message; Status.Text="Could not read the selection."; RowsVisible(false);
    }
    async void BrowseFilesClick(object? sender, RoutedEventArgs args) => await BrowseInputs(folders: false);
    async void BrowseFoldersClick(object? sender, RoutedEventArgs args) => await BrowseInputs(folders: true);

    async Task BrowseInputs(bool folders)
    {
        try
        {
            var storage = Owner.StorageProvider;
            using var start = browseFolder == null ? null : await storage.TryGetFolderFromPathAsync(browseFolder);
            IReadOnlyList<IStorageItem> items = folders
                ? await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions {
                    Title = "Choose character folders", AllowMultiple = true, SuggestedStartLocation = start })
                : await storage.OpenFilePickerAsync(new FilePickerOpenOptions {
                    Title = "Choose character files", AllowMultiple = true, SuggestedStartLocation = start,
                    FileTypeFilter = [new FilePickerFileType("Character data") {
                        Patterns = ["*.json", "*.zip", "*.sqlite", "*.sqlite3", "*.db"] }, FilePickerFileTypes.All] });
            string[] paths;
            try { paths = items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray(); }
            finally { foreach (var item in items) item.Dispose(); }
            if (items.Count == 0 || TopLevel.GetTopLevel(this) == null) return;
            if (paths.Length != items.Count) { Status.Text = "Choose files or folders stored on this device."; return; }
            browseFolder = Path.GetDirectoryName(paths[0]) ?? paths[0];
            await OpenInputs(paths);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    async void Dropped(object? sender,DragEventArgs args)
    {
        var files = args.DataTransfer.TryGetFiles();
        if (files == null) return;
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length > 0) await OpenInputs(paths);
    }
    async void RetailClick(object sender, RoutedEventArgs args) => await OpenRetail();
    void CancelRetailClick(object sender, RoutedEventArgs args) => active?.Cancel();

    internal async Task OpenRetail()
    {
        if (busy || !PlayerWorld.SupportsLocalPlay) return;
        var op = Begin();
        rows.Clear();
        FolderLabel.Text = "EVE Online · Tranquility"; ToolTip.SetTip(FolderLabel, null);
        Status.Text = "Getting the retail helper…";
        EmptyText.Text = "EVE Console will open sign-in in your browser.";
        Retail.IsEnabled = false; Browse.IsEnabled = false; DragDrop.SetAllowDrop(this, false);
        CancelRetail.IsVisible = true;
        RetailResult? result = null;
        try {
            result = await RetailService.Export(message => { if (!op.IsCancellationRequested) Status.Text = message; }, op.Token);
            op.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (op.IsCancellationRequested) {
            result = null; EmptyText.Text = "Retail import cancelled."; Status.Text = "";
        }
        catch (Exception ex) { ErrorState(ex); Status.Text = "Retail import did not finish."; }
        finally {
            End(op); CancelRetail.IsVisible = false; Retail.IsEnabled = true; Browse.IsEnabled = true; DragDrop.SetAllowDrop(this, true);
        }
        if (result == null) return;
        await OpenInputs([result.Snapshot]);
        if (result.Incomplete && rows.Count > 0 && Equals(ToolTip.GetTip(FolderLabel),result.Snapshot)) {
            scanNotes = "EVE returned an incomplete export. Preview the character to see the unavailable sections.";
            SetNotes(scanNotes); Status.Text += " · Incomplete export";
        }
    }
    void SetNotes(string text)
    {
        NotesText.Text=text; NotesBox.IsExpanded=false;
        NotesBox.IsVisible = text.Length > 0;
    }
    string scanNotes="";
    internal Task OpenFolder(string folder)=>OpenInputs([folder]);
    internal async Task OpenInputs(string[] inputs)
    {
        var op=Begin(); rows.Clear();
        FolderLabel.Text=inputs.Length==1?Path.GetFileName(Path.TrimEndingDirectorySeparator(inputs[0])):$"{inputs.Length} locations"; ToolTip.SetTip(FolderLabel, string.Join(Environment.NewLine,inputs));
        scanNotes=""; Status.Text="Finding character data…"; EmptyText.Text="Looking for accounts and characters…";
        try {
            var found=await ImportCatalog.Find(inputs,op.Token,options);
            op.Token.ThrowIfCancellationRequested();
            if(found.Sources.Count==0)
            {
                Status.Text="No supported character data found.";
                EmptyText.Text="Choose a save from another server, a Tranquility ESI export or a player bundle. ZIPs can contain any of these.";
                SetNotes(found.Note);
            }
            else
            {
                var notes=new List<string>();
                if(found.Note.Length>0)notes.Add(found.Note);
                foreach(var src in found.Sources)
                {
                    op.Token.ThrowIfCancellationRequested();
                    Status.Text="Reading "+src.Label+"…";
                    try {
                        var accounts=await Task.Run(() => src.Format.Roster(src,op.Token), op.Token);
                        op.Token.ThrowIfCancellationRequested();
                        foreach(var login in accounts)
                        {
                            rows.Add(new(src,login,null));
                            rows.AddRange(login.Pilots.Select(p=>new Choice(src,login,p)));
                        }
                    }
                    catch(Exception ex) when(!op.IsCancellationRequested)
                    { notes.Add(src.Label+" could not be read: "+ex.Message); }
                }
                RowsVisible(rows.Count>0);
                EmptyText.Text=notes.Count>0?"No accounts could be loaded.":"The detected saves have no player accounts.";
                int accountCount = rows.Count(row => row.Pilot == null);
                int characterCount = rows.Count - accountCount;
                Status.Text = $"{accountCount} account{(accountCount == 1 ? "" : "s")} · {characterCount} character{(characterCount == 1 ? "" : "s")}";
                scanNotes=string.Join(Environment.NewLine,notes);
                SetNotes(scanNotes);
                SelectionTools.IsVisible = rows.Any(c=>c.Pilot!=null);
            }
        }
        catch(OperationCanceledException) when(op.IsCancellationRequested) {}
        catch(Exception ex) {if(!op.IsCancellationRequested) ErrorState(ex);}
        finally {End(op);}
    }
    internal void Toggle(Choice row)
    {
        if(busy || reviewing || !row.Enabled) return;
        bool value=row.Checked!=true;
        if(row.Pilot==null) foreach(var child in rows.Where(c=>c.Source==row.Source && c.Login==row.Login && c.Pilot!=null)) child.Set(value);
        else row.Set(value);
        var siblings=rows.Where(c=>c.Source==row.Source && c.Login==row.Login && c.Pilot!=null).ToList();
        rows.First(c=>c.Source==row.Source && c.Login==row.Login && c.Pilot==null).Set(siblings.All(c=>c.Checked==true)?true:siblings.All(c=>c.Checked==false)?false:null);
        UpdateFooter();
    }
    void TickClick(object sender,RoutedEventArgs args) {if(((CheckBox)sender).DataContext is Choice row) Toggle(row);}
    void AllClick(object sender,RoutedEventArgs args) => SelectAll(true);
    void NoneClick(object sender,RoutedEventArgs args) => SelectAll(false);
    internal void SelectAll(bool value) {foreach(var row in rows) row.Set(row.Enabled && value); UpdateFooter();}
    void UpdateFooter()
    {
        if(busy) return;
        if(reviewing) {Action.Content="Back to selection"; Action.IsEnabled=true; Footer.Text=ImportPilot == null ? RequestAccount != null ? "Create your local login to receive the selected characters." : "Install a hosted world or stop its server to import." : $"{Prepared?.Pilots.Count ?? 0} selected"; return;}
        var chosen=rows.Where(c=>c.Pilot!=null && c.Checked==true).ToList();
        int accounts=chosen.Select(c=>(c.Source,c.Login.Id)).Distinct().Count();
        Footer.Text=chosen.Count==0?"No characters selected":$"{chosen.Count} selected · {accounts} account{(accounts==1?"":"s")}";
        Action.IsEnabled=chosen.Count>0;
    }
    async void ActionClick(object sender,RoutedEventArgs args) => await PreviewOrBack();
    async void ImportClick(object sender, RoutedEventArgs args)
    {
        if (busy || Prepared == null) return;
        var import = ImportPilot;
        if (import == null) { RequestAccount?.Invoke(); return; }
        var pilots = Prepared.Pilots.ToArray();
        if (!await Dialogs.Confirm(Owner, "Character transfer", $"Import {pilots.Length} selected character(s) into '{destination}'?")) return;
        string? world = null;
        if (pilots.Any(p => p.RetailEndpoints == null))
        {
            world = await Dialogs.Prompt(Owner, "Source world", "Name this source world. Use the same name when importing from this save again.");
            if (string.IsNullOrWhiteSpace(world)) return;
        }
        using var op = new CancellationTokenSource();
        active = op; busy = true; committing = true; IsEnabled = false;
        int completed = 0;
        try
        {
            foreach (var pilot in pilots)
            {
                var snapshot = CharacterTransfer.PilotSnapshot.From(pilot, world ?? "retail");
                string path = Path.Combine(Path.GetTempPath(), $"evesharper-transfer-{Guid.NewGuid():N}.json");
                try
                {
                    await File.WriteAllBytesAsync(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot), op.Token);
                    ImportAttempted = true;
                    await import(path, op.Token); completed++;
                }
                finally { File.Delete(path); }
            }
            Status.Text = $"Verified {completed} imported character(s) in your local world.";
        }
        catch (Exception ex) { Status.Text = $"{completed} of {pilots.Length} completed. {ex.Message}"; }
        finally { active = null; busy = false; committing = false; IsEnabled = true; }
    }
    internal async Task PreviewOrBack()
    {
        if(busy) return;
        if(reviewing)
        {
            reviewing=false; Prepared=null; Status.Text="Choose accounts or individual characters.";SetNotes(scanNotes);
            Action.Content="Preview selected"; SelectionTools.IsVisible = true; RowsVisible(true); UpdateFooter();return;
        }
        var chosen=rows.Where(c=>c.Pilot!=null && c.Checked==true).GroupBy(c=>c.Source).ToList();
        if(chosen.Count==0)return;
        var op=Begin(); EmptyText.Text="Reading selected gameplay records…";
        try {
            var batch=new ImportPreview([],[]);
            foreach(var group in chosen)
            {
                var selection=group.Select(c=>new Selection(c.Pilot!.Id,c.Login.Id,c.Login.Username,c.Pilot.Name)).ToList();
                var part=await Task.Run(() => group.Key.Format.Prepare(group.Key,selection,op.Token), op.Token);
                op.Token.ThrowIfCancellationRequested();
                batch.Pilots.AddRange(part.Pilots);
                batch.MissingSections.AddRange(part.MissingSections.Select(s=>group.Key.Label+" · "+s));
            }
            Prepared=batch; reviewing=true; RowsVisible(true);
            Status.Text=batch.MissingSections.Count>0?"Some sections are unavailable. Review the import details below.":"Selected gameplay records loaded.";
            SetNotes(string.Join(Environment.NewLine,batch.MissingSections));
        }
        catch(OperationCanceledException) when(op.IsCancellationRequested) {}
        catch(Exception ex) {
            if(!op.IsCancellationRequested) {Prepared=null; reviewing=false; RowsVisible(true); SelectionTools.IsVisible = true; Status.Text=ex.Message;}
        }
        finally {End(op);}
    }
}
