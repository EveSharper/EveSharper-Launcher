using System.IO;
using System.Text.Json;

namespace EveSharper.Transfer;

internal interface IImportFormat
{
    string Name {get;}
    bool MatchesFile(string file);
    bool MatchesJson(JsonElement json)=>false;
    bool MatchesKey(string key)=>false;
    string ArchiveName(ImportFiles files,string member,CancellationToken token)=>Name;
    void InspectFolder(string path, Dictionary<string,string> installations) {}
    Task<DiscoveryResult> ResolveFolders(Dictionary<string,string> installations,ProbeOptions? options,CancellationToken token)
        => Task.FromResult(new DiscoveryResult([],""));
    Task<List<Login>> Roster(Source source,CancellationToken token);
    Task<ImportPreview> Prepare(Source source,IReadOnlyList<Selection> selection,CancellationToken token);
}

internal sealed class EveJsFormat : IImportFormat
{
    public string Name=>"EveJS";
    public bool MatchesFile(string name)=>name.Equals("gamestore.sqlite",StringComparison.OrdinalIgnoreCase);
    public string ArchiveName(ImportFiles files,string member,CancellationToken token)
    {
        var parts=member.Split('/');
        for(int n=parts.Length-1;n>=0;n--) {
            string prefix=n==0?"":string.Join('/',parts,0,n)+"/";
            var manifest=files.Json(prefix+"config/version.json",token);
            if(manifest is JsonElement {ValueKind:JsonValueKind.Object} root &&
                root.TryGetProperty("evejsVersion",out var version) && version.ValueKind==JsonValueKind.String)
                return Name+" "+version.GetString();
        }
        return Name;
    }
    public void InspectFolder(string path,Dictionary<string,string> installations)
    {
        if(Discovery.VersionOf(path) is string version) installations[path]="EveJS "+version;
        else if(Directory.Exists(Path.Combine(path,"server","src","gameStore")))installations[path]="EveJS · "+Path.GetFileName(path);
    }
    public Task<DiscoveryResult> ResolveFolders(Dictionary<string,string> installations,ProbeOptions? options,CancellationToken token)
        => Discovery.Installations(installations,token,options);
    public Task<List<Login>> Roster(Source source,CancellationToken token)=>Transfer.Roster(source,token);
    public Task<ImportPreview> Prepare(Source source,IReadOnlyList<Selection> selection,CancellationToken token)=>Transfer.Prepare(source,selection,token);
}

internal static class ImportCatalog
{
    public static readonly IImportFormat EveJs=new EveJsFormat();
    static readonly IImportFormat[] Formats=[EveJs,new RetailFormat(),new BundleFormat()];
    static readonly HashSet<string> Exclude=new(StringComparer.OrdinalIgnoreCase){".git","node_modules"};
    static readonly HashSet<string> InstallCode=new(StringComparer.OrdinalIgnoreCase){"server","content-packs","externalservices","parity","doc","scripts","tools","docker","config"};
    static bool IsDatabase(string extension)=>extension is ".sqlite" or ".sqlite3" or ".db";
    static IImportFormat? Sniff(ImportFiles files,string file)
    {
        string extension=Path.GetExtension(file).ToLowerInvariant();
        if(IsDatabase(extension))return files.Prefix(file,16).AsSpan().SequenceEqual("SQLite format 3\0"u8)?EveJs:null;
        if(extension!=".json")return null;
        ReadOnlySpan<byte> prefix=files.Prefix(file,4096);
        if(prefix.StartsWith(new byte[]{0xef,0xbb,0xbf}))prefix=prefix[3..];
        var json=new Utf8JsonReader(prefix,isFinalBlock:false,state:default);
        try {
            if(!json.Read() || json.TokenType!=JsonTokenType.StartObject)return null;
            while(json.Read()) {
                if(json.TokenType!=JsonTokenType.PropertyName || json.CurrentDepth!=1)continue;
                string key=json.GetString()!;
                var match=Formats.FirstOrDefault(f=>f.MatchesKey(key));
                if(match!=null)return match;
            }
        } catch(JsonException) { }
        return null;
    }
    public static Task<DiscoveryResult> Find(IEnumerable<string> paths,CancellationToken token,ProbeOptions? options=null)
        =>Task.Run(()=>Scan(paths,options,token),token);
    static async Task<DiscoveryResult> Scan(IEnumerable<string> paths,ProbeOptions? options,CancellationToken token)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates=new List<Source>();
        var sources=new List<Source>();
        var notes=new List<string>();
        var folders=Formats.ToDictionary(f=>f,_=>new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase));
        var pending=new Stack<(string path,bool direct)>(paths.Select(p=>(Path.GetFullPath(p),true)).Reverse());
        void Add(string path,string? archive,IImportFormat format,string? name=null)
        {
            string? item=archive==null ? Path.GetFileName(Path.GetDirectoryName(path)) : Path.GetFileName(archive);
            if(string.IsNullOrEmpty(item))item=Path.GetFileName(path);
            string label=name ?? format.Name;
            candidates.Add(new(label+" · "+item,path){Format=format,Archive=archive});
        }
        void ReadFile(string path,bool direct)
        {
            if(Path.GetExtension(path).Equals(".zip",StringComparison.OrdinalIgnoreCase)) {
                using var files=new ImportFiles("",path,token);
                foreach(var member in files.Members) {
                    token.ThrowIfCancellationRequested();
                    try {
                        var format=Formats.FirstOrDefault(f=>f.MatchesFile(Path.GetFileName(member))) ?? Sniff(files,member);
                        if(format==null)continue;
                        Add(member,path,format,format.ArchiveName(files,member,token));
                    }
                    catch(Exception ex) when(ex is IOException or NotSupportedException or InvalidDataException or JsonException)
                    {notes.Add(Path.GetFileName(path)+" › "+member+" · "+ex.Message);}
                }
                return;
            }
            var reader=Formats.FirstOrDefault(f=>f.MatchesFile(Path.GetFileName(path)));
            if(reader==null) {
                using var files=new ImportFiles(Path.GetDirectoryName(path)!,null,token);
                reader=Sniff(files,Path.GetFileName(path));
                if(direct && reader==null && Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase)) {
                    if(files.Json(Path.GetFileName(path),token) is JsonElement json && json.ValueKind==JsonValueKind.Object)
                        reader=Formats.FirstOrDefault(f=>f.MatchesJson(json));
                }
            }
            if(reader!=null)Add(path,null,reader);
            else if(direct)notes.Add(Path.GetFileName(path)+" has no supported character data.");
        }
        while(pending.TryPop(out var next)) {
            token.ThrowIfCancellationRequested();
            string path=Path.TrimEndingDirectorySeparator(next.path);
            if(!seen.Add(path))continue;
            try {
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0)continue;
                if((attributes&FileAttributes.Directory)==0) {ReadFile(path,next.direct);continue;}
                foreach(var f in Formats)f.InspectFolder(path,folders[f]);
                bool install=folders[EveJs].ContainsKey(path);
                foreach(var child in Directory.EnumerateFileSystemEntries(path)) {
                    string name=Path.GetFileName(child);
                    if(Exclude.Contains(name) || install && InstallCode.Contains(name)) continue;
                    string extension=Path.GetExtension(name).ToLowerInvariant();
                    if(Directory.Exists(child) || extension is ".zip" or ".json" || IsDatabase(extension) || Formats.Any(f=>f.MatchesFile(name)))
                        pending.Push((child,false));
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
            {notes.Add(Path.GetFileName(path)+" · "+ex.Message);}
        }
        foreach(var format in Formats) {
            var result=await format.ResolveFolders(folders[format],options,token);
            sources.AddRange(result.Sources);
            if(result.Note.Length>0)notes.Add(result.Note);
        }
        sources.AddRange(candidates);
        sources=sources.DistinctBy(s=>string.Join('\0',s.Archive,s.Disk,s.Mount,s.Path),StringComparer.OrdinalIgnoreCase).ToList();
        var ambiguous=sources.GroupBy(s=>s.Label,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        sources=sources.Select(s=>ambiguous.Contains(s.Label)?s with {Label=s.Label+" · "+s.Location}:s).OrderBy(s=>s.Label,StringComparer.OrdinalIgnoreCase).ToList();
        return new(sources,string.Join(Environment.NewLine,notes.Distinct()));
    }
}

