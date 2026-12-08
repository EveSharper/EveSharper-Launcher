using System.IO;
using System.Text.Json;

namespace EveSharper.Transfer;

internal abstract class JsonFormat : IImportFormat
{
    protected sealed record Character(Selection Identity,JsonElement Entry);
    protected sealed record Account(Login Login,List<Character> Characters);
    public abstract string Name {get;}
    protected abstract string Filename {get;}
    protected abstract string VersionKey {get;}
    public bool MatchesFile(string file)=>file.Equals(Filename,StringComparison.OrdinalIgnoreCase);
    public bool MatchesJson(JsonElement json)=>json.TryGetProperty(VersionKey,out _);
    public bool MatchesKey(string key)=>key==VersionKey;
    protected abstract List<Account> Accounts(JsonElement manifest);
    protected abstract PreparedPilot PilotData(Source source,ImportFiles files,Character character,CancellationToken token);
    protected static string Text(JsonElement entry,string key) =>
        entry.GetProperty(key).GetString() is {Length:>0} value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidDataException("Missing "+key+".");
    protected static long Id(JsonElement entry,string key) =>
        entry.GetProperty(key).TryGetInt64(out long value) && value>0 ? value : throw new InvalidDataException("Invalid "+key+".");
    protected static Account Group(JsonElement entry,string idKey,long accountId)
    {
        string username=Text(entry,"username");
        var characters=new List<Character>();
        var ids=new HashSet<long>();
        foreach(var pilot in entry.GetProperty("characters").EnumerateArray()) {
            var id=Id(pilot,idKey);
            if(!ids.Add(id))throw new InvalidDataException("Duplicate character ID in account "+username+".");
            characters.Add(new(new(id,accountId,username,Text(pilot,"characterName")),pilot));
        }
        var pilots=characters.Select(c=>new Pilot(c.Identity.Id,accountId,c.Identity.Name)).ToList();
        return new(new(accountId,username,pilots),characters);
    }
    List<Account> Read(Source source,ImportFiles files,CancellationToken token)
    {
        var manifest=files.Json(ImportFiles.Member(source),token) ?? throw new FileNotFoundException("Missing export manifest.");
        if(manifest.ValueKind!=JsonValueKind.Object || !manifest.TryGetProperty(VersionKey,out var version) ||
            version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out int n) || n!=1)
            throw new InvalidDataException("Unrecognized "+Name+" manifest version.");
        return Accounts(manifest);
    }
    public Task<List<Login>> Roster(Source source,CancellationToken token)=>Task.Run(()=>{
        using var files=ImportFiles.For(source,token);
        return Read(source,files,token).Select(a=>a.Login).ToList();
    },token);
    public Task<ImportPreview> Prepare(Source source,IReadOnlyList<Selection> selection,CancellationToken token)=>Task.Run(()=>{
        using var files=ImportFiles.For(source,token);
        var available=Read(source,files,token).SelectMany(a=>a.Characters).ToDictionary(c=>c.Identity);
        if(selection.Count==0 || selection.Distinct().Count()!=selection.Count || !selection.All(available.ContainsKey))
            throw new IOException("The account roster changed. Choose the source again to refresh it.");
        var preview=new ImportPreview([],[]);
        foreach(var id in selection) {
            token.ThrowIfCancellationRequested();
            var pilot=PilotData(source,files,available[id],token) with {Origin=source};
            preview.Pilots.Add(pilot);
            if(pilot.Unavailable.Count>0)preview.MissingSections.Add(id.Name+" · "+string.Join(", ",pilot.Unavailable.Order()));
        }
        return preview;
    },token);
}

internal sealed class BundleFormat : JsonFormat
{
    public override string Name=>"Player bundle";
    protected override string Filename=>"players-bundle.json";
    protected override string VersionKey=>"bundleVersion";
    protected override List<Account> Accounts(JsonElement manifest) =>
        manifest.GetProperty("accounts").EnumerateArray().Select((a,i)=>Group(a,"originalCharacterID",i+1)).ToList();
    protected override PreparedPilot PilotData(Source source,ImportFiles files,Character character,CancellationToken token)
    {
        var e=character.Entry;
        var record=e.GetProperty("record");
        var skills=e.GetProperty("skills");
        if(record.ValueKind!=JsonValueKind.Object || skills.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Invalid character record or skills in player bundle.");
        var items=e.GetProperty("items").EnumerateArray().ToList();
        var seen=new HashSet<long>();
        foreach(var item in items) {
            if(!seen.Add(Id(item,"itemID")))throw new InvalidDataException("Duplicate item ID in player bundle.");
        }
        var research=new Dictionary<long,JsonElement>();
        if(e.TryGetProperty("blueprintResearch",out var bp))
            foreach(var pair in bp.EnumerateObject()) {
                if(!long.TryParse(pair.Name,out var id) || id<=0 || !research.TryAdd(id,pair.Value))
                    throw new InvalidDataException("Invalid blueprint key in player bundle.");
            }
        var extras=new Dictionary<string,JsonElement>();
        foreach(var key in new[]{"simple","mail","notifications"})
            if(e.TryGetProperty(key,out var value))extras[key]=value;
        return new(character.Identity,record,skills,items,research,extras);
    }
}

