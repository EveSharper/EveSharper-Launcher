using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace EveSharper.Transfer;

internal sealed record ReadQuery(string Name, string Table, string Sql, string? FastTable=null, string? FastSql=null, bool Optional=false);
internal sealed record ResultSet(string Name, List<string?[]>? Rows);
internal sealed record Pilot(long Id, long AccountId, string Name);
internal sealed record Login(long Id, string Username, List<Pilot> Pilots);
internal sealed record Selection(long Id, long AccountId, string Account, string Name);
internal sealed record PreparedPilot(Selection Identity, JsonElement Character, JsonElement? Skills,
    List<JsonElement> Items, Dictionary<long, JsonElement> BlueprintResearch, Dictionary<string,JsonElement> Extra)
{
    public Source? Origin {get; init;}
    public IReadOnlySet<string> Unavailable {get;init;}=new HashSet<string>();
    public Dictionary<string,JsonElement>? RetailEndpoints {get;init;}
    public string SkillsDisplay => Unavailable.Contains("skills") ? "—" : SkillCount.ToString();
    public string ItemsDisplay => Unavailable.Contains("assets") ? "—" : ItemCount.ToString();
    public string ImplantsDisplay => Unavailable.Contains("implants") ? "—" : ImplantCount.ToString();
    public string BlueprintsDisplay => Unavailable.Contains("blueprints") ? "—" : BlueprintCount.ToString();
    public string SkillsAndItems => $"Skills {SkillsDisplay}   ·   Items {ItemsDisplay}";
    public string ImplantsAndBlueprints => $"Implants {ImplantsDisplay}   ·   Blueprints {BlueprintsDisplay}";
    public string SourceName => Origin?.Label ?? "";
    public string Name => Identity.Name;
    public string Account => Identity.Account;
    public int SkillCount => Skills?.EnumerateObject().Count() ?? 0;
    public int ItemCount => Items.Count;
    public int ImplantCount => Character.TryGetProperty("implants",out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
    public int BlueprintCount => RetailEndpoints!=null ? BlueprintResearch.Count : Items.Count(item => item.TryGetProperty("categoryID",out var cat) && cat.ValueKind == JsonValueKind.Number && cat.GetInt64() == 9
        || BlueprintResearch.ContainsKey(item.GetProperty("itemID").GetInt64()));
}
internal sealed record ImportPreview(List<PreparedPilot> Pilots, List<string> MissingSections);
internal static class Transfer
{
    const string Accounts = "SELECT CAST(json_extract(json,'$.id') AS TEXT),key FROM accounts";
    const string FastAccounts = "SELECT CAST(account_id AS TEXT),legacy_key FROM login_accounts";
    const string Characters = "SELECT key, CAST(json_extract(json,'$.accountId') AS TEXT),json_extract(json,'$.characterName') FROM characters WHERE coalesce(json_extract(json,'$.isDeleted'),0)=0";
    const string FastCharacters = "SELECT legacy_key, CAST(account_id AS TEXT),character_name FROM character_records WHERE coalesce(is_deleted,0)=0";
    static List<ReadQuery> RosterQueries() => [
        new("accounts","accounts",Accounts,"login_accounts",FastAccounts),
        new("characters","characters",Characters,"character_records",FastCharacters)];
    static long Id(string? value) => long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out long id) && id>0
        ? id : throw new InvalidDataException("A player record has an invalid ID.");
    static string Name(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException("A player record is missing its name.");
    static async Task<Dictionary<string,List<string?[]>?>> Read(Source source,List<ReadQuery> queries,CancellationToken token)
    {
        List<ResultSet> sets;
        if (source.Mount == null)
        {
            List<ResultSet> ReadFile(string path) {
                using var db = new NativeStore(path);
                db.Query("PRAGMA query_only=ON",token);
                db.Query("BEGIN",token);
                if((source.Disk!=null || source.Archive!=null) && db.Query("PRAGMA quick_check(1)",token).SingleOrDefault()?[0]!="ok")
                    throw new InvalidDataException("The offline SQLite snapshot failed its integrity check.");
                var tables = db.Query("SELECT name FROM sqlite_master WHERE type IN ('table','view')",token).Select(r=>r[0]!).ToHashSet();
                var results = new List<ResultSet>();
                foreach (var q in queries)
                {
                    if (!tables.Contains(q.Table) && !q.Optional) throw new InvalidDataException($"The server save has no {q.Table} table. Check that this is a player save.");
                    string sql = q.FastTable != null && tables.Contains(q.FastTable) ? q.FastSql! : q.Sql;
                    results.Add(new(q.Name,tables.Contains(q.Table) ? db.Query(sql,token) : null));
                }
                db.Query("COMMIT",token);
                return results;
            }
            sets=await Task.Run(()=>{
                if(source.Archive!=null) {
                    using var files=ImportFiles.For(source,token);
                    return files.WithDatabase(source.Path,ReadFile,token);
                }
                return source.Disk==null?ReadFile(source.Path):OfflineDisk.Read(source,ReadFile,token);
            },token);
        }
        else
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("EveSharper.Transfer.VolumeReader.js")!;
            using var reader = new StreamReader(stream);
            string script = reader.ReadToEnd();
            // Only the matched data mount is visible. The server and its entrypoint stay stopped.
            string output = await Discovery.Docker(["run","--rm","-i","--pull=never","--network","none","--read-only","--cap-drop","ALL",
                "--security-opt","no-new-privileges","--mount",source.Mount,"--entrypoint","node",source.Image!,"--no-warnings","-e",script],
                JsonSerializer.Serialize(new {path=source.Path,queries}),token);
            sets = JsonSerializer.Deserialize<List<ResultSet>>(output) ?? throw new InvalidDataException("Docker returned no snapshot.");
        }
        return sets.ToDictionary(s=>s.Name,s=>s.Rows);
    }
    static List<Login> BuildRoster(Dictionary<string,List<string?[]>?> data)
    {
        var accounts = data["accounts"]!.Select(r=>new Login(Id(r[0]),Name(r[1]),[])).ToDictionary(a=>a.Id);
        foreach (var row in data["characters"]!)
        {
            // Fixture/NPC characters without an owning player account are outside the roster.
            if (!long.TryParse(row[1],out var owner) || !accounts.TryGetValue(owner,out var account)) continue;
            account.Pilots.Add(new(Id(row[0]),owner,Name(row[2])));
        }
        foreach (var a in accounts.Values) a.Pilots.Sort((x,y)=>StringComparer.OrdinalIgnoreCase.Compare(x.Name,y.Name));
        return accounts.Values.OrderBy(a=>a.Username,StringComparer.OrdinalIgnoreCase).ToList();
    }
    public static async Task<List<Login>> Roster(Source source,CancellationToken token) => BuildRoster(await Read(source,RosterQueries(),token));
    public static async Task<ImportPreview> Prepare(Source source,IReadOnlyList<Selection> selected,CancellationToken token)
    {
        if (selected.Count == 0 || selected.Any(s=>s.Id<=0) || selected.Select(s=>s.Id).Distinct().Count()!=selected.Count)
            throw new InvalidDataException("Select one or more distinct characters.");
        // Only validated integer IDs are interpolated. Names and paths never enter SQL.
        string ids = string.Join(",",selected.Select(s=>s.Id.ToString(CultureInfo.InvariantCulture)));
        string keys = string.Join(",",selected.Select(s=>"'" + s.Id.ToString(CultureInfo.InvariantCulture) + "'"));
        string items = $"SELECT key FROM items WHERE key=CAST(CAST(key AS INTEGER) AS TEXT) AND CAST(key AS INTEGER)>0 AND json_extract(json,'$.ownerID') IN ({ids})";
        string fastItems = $"SELECT legacy_key FROM inventory_items WHERE owner_id IN ({ids})";
        var qs = RosterQueries();
        qs.AddRange([
            new("records","characters",$"SELECT key,json FROM characters WHERE key IN ({keys})"),
            new("skills","skills",$"SELECT key,json FROM skills WHERE key IN ({keys})"),
            new("items","items",$"SELECT key,json FROM items WHERE key IN ({items})","inventory_items",$"SELECT key,json FROM items WHERE key IN ({fastItems})"),
            new("blueprint research","industryBlueprintState",$"SELECT substr(key,9),json FROM industryBlueprintState WHERE key IN (SELECT 'records'||char(31)||key FROM ({items}))",
                "inventory_items",$"SELECT substr(key,9),json FROM industryBlueprintState WHERE key IN (SELECT 'records'||char(31)||legacy_key FROM ({fastItems}))",true),
            new("wallet","walletAuthorityState",$"SELECT substr(key,11),json FROM walletAuthorityState WHERE key IN (SELECT 'character:'||key FROM characters WHERE key IN ({keys}))",Optional:true),
            new("skill queue","skillQueues",$"SELECT key,json FROM skillQueues WHERE key IN ({keys})",Optional:true),
            new("fittings","savedFittings",$"SELECT substr(key,8),json FROM savedFittings WHERE key IN (SELECT 'owners'||char(31)||key FROM characters WHERE key IN ({keys}))",Optional:true),
            new("loyalty points","lpWallets",$"SELECT substr(key,18),json FROM lpWallets WHERE key IN (SELECT 'characterWallets'||char(31)||key FROM characters WHERE key IN ({keys}))",Optional:true),
            new("pending","_persistence_outbox","SELECT 1 FROM _persistence_outbox WHERE state='pending' AND table_name IN ('accounts','characters','skills','items','industryBlueprintState','walletAuthorityState','skillQueues','savedFittings','lpWallets') LIMIT 1",Optional:true)]);
        var data = await Read(source,qs,token);
        if (data["pending"]?.Count>0) throw new IOException("The server still has unsaved player changes. Let it finish saving, then retry.");
        var current = BuildRoster(data).SelectMany(a=>a.Pilots.Select(p=>new Selection(p.Id,a.Id,a.Username,p.Name))).ToHashSet();
        if (!selected.All(current.Contains)) throw new IOException("The account roster changed. Select the folder again to refresh it.");
        Dictionary<long,JsonElement> Records(string section) => (data[section] ?? []).ToDictionary(r=>Id(r[0]),r=>{
            using var doc=JsonDocument.Parse(r[1] ?? throw new InvalidDataException($"Missing {section} data."));
            if(doc.RootElement.ValueKind!=JsonValueKind.Object) throw new InvalidDataException($"Invalid {section} data.");
            return doc.RootElement.Clone();
        });
        var records=Records("records"); var skills=Records("skills"); var inventory=Records("items"); var research=Records("blueprint research");
        var byOwner=inventory.ToLookup(pair=>pair.Value.GetProperty("ownerID").GetInt64());
        string[] extras=["wallet","skill queue","fittings","loyalty points"];
        var extraData=extras.ToDictionary(key=>key,Records);
        var pilots=new List<PreparedPilot>();
        foreach(var identity in selected)
        {
            token.ThrowIfCancellationRequested();
            var owned=new List<JsonElement>();
            var blueprints=new Dictionary<long,JsonElement>();
            foreach(var pair in byOwner[identity.Id])
            {
                if (!pair.Value.TryGetProperty("itemID",out var key) || key.GetInt64()!=pair.Key) throw new InvalidDataException("Inventory item ID disagrees with its stored key.");
                owned.Add(pair.Value);
                if (research.TryGetValue(pair.Key,out var bp)) blueprints.Add(pair.Key,bp);
            }
            var extra=extras.Where(k=>extraData[k].ContainsKey(identity.Id)).ToDictionary(k=>k,k=>extraData[k][identity.Id]);
            pilots.Add(new PreparedPilot(identity,records[identity.Id],skills.TryGetValue(identity.Id,out var sk)?sk:null,owned,blueprints,extra){Origin=source});
        }
        return new(pilots,qs.Where(q=>q.Optional && q.Name!="pending" && data[q.Name]==null).Select(q=>q.Name).ToList());
    }
}
