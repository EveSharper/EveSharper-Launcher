using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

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
    public FontWeight Weight => Pilot==null?FontWeights.SemiBold:FontWeights.Normal;
    public string Detail => Pilot==null ? $"{Login.Pilots.Count} character{(Login.Pilots.Count==1?"":"s")}" : Pilot.Id.ToString();
    public string AccessibleName => Pilot?.Name ?? Login.Username;
    public string IdText => Pilot?.Id.ToString() ?? "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(bool? value) {Checked=value; PropertyChanged?.Invoke(this,new(nameof(Checked)));}
}

public partial class MainWindow : Window
{
    readonly List<Choice> rows=[];
    CancellationTokenSource? active;
    bool busy, reviewing;
    readonly ProbeOptions? options;
    internal RetailImport RetailService { get; set; } = RetailImport.Installed();
    string browseFolder=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal ImportPreview? Prepared { get; private set; }
    internal IReadOnlyList<Choice> Choices => rows;
    public MainWindow() { InitializeComponent(); Closed+=(_,_)=>active?.Cancel(); }
    internal MainWindow(ProbeOptions? options):this() {this.options=options;}
    CancellationTokenSource Begin()
    {
        active?.Cancel();
        active=new(); busy=true; Prepared=null; reviewing=false;
        RowsVisible(false); Footer.Text="Reading character data…"; Action.IsEnabled=false; Action.Content="Preview selected";
        SetNotes("");
        SelectionTools.Visibility=Visibility.Collapsed;
        return active;
    }
    void End(CancellationTokenSource op)
    {
        if (active==op) {active=null; busy=false; UpdateFooter();}
        op.Dispose();
    }
    void RowsVisible(bool show)
    {
        EmptyBox.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        RosterGrid.Visibility=show && !reviewing?Visibility.Visible:Visibility.Collapsed;
        PreviewGrid.Visibility=show && reviewing?Visibility.Visible:Visibility.Collapsed;
    }
    void ErrorState(Exception ex)
    {
        rows.Clear(); RosterGrid.ItemsSource=null; PreviewGrid.ItemsSource=null; Prepared=null; reviewing=false;
        EmptyText.Text=ex.Message; Status.Text="Could not read the selection."; RowsVisible(false);
    }
    async void BrowseClick(object sender,RoutedEventArgs args)
    {
        var picker=new InputPicker(browseFolder){Owner=this};
        if(picker.ShowDialog()!=true)return;
        browseFolder=picker.CurrentFolder;
        await OpenInputs(picker.SelectedPaths);
    }
    async void Dropped(object sender,DragEventArgs args)
    {
        if(args.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length>0)await OpenInputs(paths);
    }
    async void RetailClick(object sender, RoutedEventArgs args) => await OpenRetail();
    void CancelRetailClick(object sender, RoutedEventArgs args) => active?.Cancel();

    internal async Task OpenRetail()
    {
        if (busy) return;
        var op = Begin();
        rows.Clear(); RosterGrid.ItemsSource = null; PreviewGrid.ItemsSource = null;
        FolderLabel.Text = "EVE Online · Tranquility"; FolderLabel.ToolTip = null;
        TitleText.Text = "Import characters"; Status.Text = "Getting the retail helper…";
        EmptyText.Text = "EVE Console will open sign-in in your browser.";
        Retail.IsEnabled = false; Browse.IsEnabled = false; AllowDrop = false;
        CancelRetail.Visibility = Visibility.Visible;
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
            End(op); CancelRetail.Visibility = Visibility.Collapsed; Retail.IsEnabled = true; Browse.IsEnabled = true; AllowDrop = true;
        }
        if (result == null) return;
        await OpenInputs([result.Snapshot]);
        if (result.Incomplete && rows.Count > 0 && FolderLabel.Text == result.Snapshot) {
            scanNotes = "EVE returned an incomplete export. Preview the character to see the unavailable sections.";
            SetNotes(scanNotes); Status.Text += " · Incomplete export";
        }
    }
    void SetNotes(string text)
    {
        NotesText.Text=text; NotesBox.IsExpanded=false;
        NotesBox.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }
    string scanNotes="";
    internal Task OpenFolder(string folder)=>OpenInputs([folder]);
    internal async Task OpenInputs(string[] inputs)
    {
        var op=Begin(); rows.Clear(); RosterGrid.ItemsSource=null; PreviewGrid.ItemsSource=null;
        FolderLabel.Text=inputs.Length==1?inputs[0]:$"{inputs.Length} locations"; FolderLabel.ToolTip=string.Join(Environment.NewLine,inputs);
        scanNotes=""; TitleText.Text="Import characters"; Status.Text="Finding character data…"; EmptyText.Text="Looking for accounts and characters…";
        try {
            var found=await ImportCatalog.Find(inputs,op.Token,options);
            op.Token.ThrowIfCancellationRequested();
            if(found.Sources.Count==0)
            {
                Status.Text="No supported character data found.";
                EmptyText.Text="Choose an EveJS save, a Tranquility ESI export or a player bundle. ZIPs can contain any of these.";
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
                        var accounts=await src.Format.Roster(src,op.Token);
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
                RosterGrid.ItemsSource=rows; RowsVisible(rows.Count>0);
                EmptyText.Text=notes.Count>0?"No accounts could be loaded.":"The detected saves have no player accounts.";
                Status.Text=$"{rows.Count(r=>r.Pilot==null)} accounts · {rows.Count(r=>r.Pilot!=null)} characters";
                scanNotes=string.Join(Environment.NewLine,notes);
                SetNotes(scanNotes);
                SelectionTools.Visibility=rows.Any(c=>c.Pilot!=null)?Visibility.Visible:Visibility.Collapsed;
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
        if(reviewing) {Action.Content="Back to selection"; Action.IsEnabled=true; Footer.Text="Read-only preview · Sharper database import is pending"; return;}
        var chosen=rows.Where(c=>c.Pilot!=null && c.Checked==true).ToList();
        int accounts=chosen.Select(c=>(c.Source,c.Login.Id)).Distinct().Count();
        Footer.Text=chosen.Count==0?"No characters selected":$"{chosen.Count} selected · {accounts} account{(accounts==1?"":"s")}";
        Action.IsEnabled=chosen.Count>0;
    }
    async void ActionClick(object sender,RoutedEventArgs args) => await PreviewOrBack();
    internal async Task PreviewOrBack()
    {
        if(busy) return;
        if(reviewing)
        {
            reviewing=false; Prepared=null; PreviewGrid.ItemsSource=null; TitleText.Text="Import characters"; Status.Text="Choose accounts or individual characters.";SetNotes(scanNotes);
            Action.Content="Preview selected"; SelectionTools.Visibility=Visibility.Visible; RowsVisible(true); UpdateFooter();return;
        }
        var chosen=rows.Where(c=>c.Pilot!=null && c.Checked==true).GroupBy(c=>c.Source).ToList();
        if(chosen.Count==0)return;
        var op=Begin(); EmptyText.Text="Reading selected gameplay records…";
        try {
            var batch=new ImportPreview([],[]);
            foreach(var group in chosen)
            {
                var selection=group.Select(c=>new Selection(c.Pilot!.Id,c.Login.Id,c.Login.Username,c.Pilot.Name)).ToList();
                var part=await group.Key.Format.Prepare(group.Key,selection,op.Token);
                op.Token.ThrowIfCancellationRequested();
                batch.Pilots.AddRange(part.Pilots);
                batch.MissingSections.AddRange(part.MissingSections.Select(s=>group.Key.Label+" · "+s));
            }
            Prepared=batch; reviewing=true; PreviewGrid.ItemsSource=batch.Pilots; RowsVisible(true); TitleText.Text="Character preview";
            Status.Text=batch.MissingSections.Count>0?"Some sections are unavailable. Review the import details below.":"Selected gameplay records loaded.";
            SetNotes(string.Join(Environment.NewLine,batch.MissingSections));
        }
        catch(OperationCanceledException) when(op.IsCancellationRequested) {}
        catch(Exception ex) {
            if(!op.IsCancellationRequested) {Prepared=null; reviewing=false; RowsVisible(true); SelectionTools.Visibility=Visibility.Visible; Status.Text=ex.Message;}
        }
        finally {End(op);}
    }
}
