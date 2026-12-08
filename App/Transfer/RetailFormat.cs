using System.IO;
using System.Text.Json;

namespace EveSharper.Transfer;

internal sealed class RetailFormat : JsonFormat
{
    static readonly string[] Sections=["public","skills","assets","blueprints","implants","wallet","skillqueue","fittings",
        "location","ship","attributes","clones","loyalty_points","asset_names","asset_locations","portrait","standings",
        "corporation_history","fatigue","industry_jobs","mining","wallet_journal","wallet_transactions","orders","orders_history"];
    public override string Name=>"Tranquility ESI";
    protected override string Filename=>"account.json";
    protected override string VersionKey=>"dumpVersion";
    protected override List<Account> Accounts(JsonElement manifest)=>[Group(manifest,"characterID",1)];

    protected override PreparedPilot PilotData(Source source,ImportFiles files,Character character,CancellationToken token)
    {
        var who=character.Identity;
        string directory=ImportFiles.Relative(Text(character.Entry,"dir"));
        var parts=directory.Split('/');
        if(parts.Length!=2 || !parts[0].Equals("characters",StringComparison.OrdinalIgnoreCase) ||
            !parts[1].StartsWith(who.Id+"_",StringComparison.Ordinal))
            throw new InvalidDataException("Character directory disagrees with the manifest for "+who.Name+".");
        string manifest=ImportFiles.Member(source);
        string prefix=manifest[..(manifest.LastIndexOf('/')+1)]+directory+"/";
        var meta=files.Json(prefix+"_meta.json",token);
        if(meta is JsonElement m && Id(m,"characterID")!=who.Id)
            throw new InvalidDataException("Character ID disagrees with the export metadata for "+who.Name+".");
        var data=new Dictionary<string,JsonElement>();
        var missing=new HashSet<string>();
        // The exporter can return HTTP 200 and partial rows after a later page or chunk fails.
        // The individual failure is recorded in the character metadata.
        var partial=new HashSet<string>();
        var metadata=meta ?? (character.Entry.TryGetProperty("meta",out var embedded)?embedded:(JsonElement?)null);
        if(metadata is JsonElement details && details.TryGetProperty("esiErrors",out var failures))
            foreach(var failure in failures.EnumerateArray()) {
                string route=Text(failure,"path").TrimEnd('/');
                string start="/characters/"+who.Id+"/";
                if(!route.StartsWith(start,StringComparison.Ordinal))continue;
                string section=route[start.Length..] switch {
                    "assets/names"=>"asset_names","assets/locations"=>"asset_locations","wallet/journal"=>"wallet_journal",
                    "wallet/transactions"=>"wallet_transactions","orders/history"=>"orders_history",var other=>other
                };
                partial.Add(section);
            }
        foreach(string key in Sections) {
            var json=files.Json(prefix+key+".json",token);
            if(partial.Contains(key) || json is not JsonElement e || e.ValueKind!=JsonValueKind.Object ||
                !e.TryGetProperty("ok",out var ok) || ok.ValueKind!=JsonValueKind.True ||
                (e.TryGetProperty("statusCode",out var status) && (status.GetInt32() is <200 or >=300)) ||
                (e.TryGetProperty("error",out var err) && err.ValueKind!=JsonValueKind.Null) ||
                !e.TryGetProperty("data",out var value) || value.ValueKind==JsonValueKind.Null) {
                missing.Add(key);
                continue;
            }
            data[key]=value;
        }
        if(data.Count==0) throw new InvalidDataException("No readable ESI sections for "+who.Name+". Keep account.json and its characters folder together.");
        var record=new Dictionary<string,object>{{"characterID",who.Id},{"characterName",who.Name}};
        if(data.TryGetValue("implants",out var implants))
            record["implants"]=implants.EnumerateArray().Select(i=>new {typeID=i.GetInt64()}).ToArray();
        JsonElement? skills=null;
        if(data.TryGetValue("skills",out var sheet)) {
            var trained=sheet.GetProperty("skills").EnumerateArray().ToDictionary(s=>Id(s,"skill_id"),s=>new {
                typeID=Id(s,"skill_id"),trainedSkillLevel=s.GetProperty("trained_skill_level").GetInt32(),
                effectiveSkillLevel=s.GetProperty("active_skill_level").GetInt32(),trainedSkillPoints=s.GetProperty("skillpoints_in_skill").GetInt64()
            });
            skills=JsonSerializer.SerializeToElement(trained);
            if(sheet.TryGetProperty("total_sp",out var sp))record["skillPoints"]=sp;
            if(sheet.TryGetProperty("unallocated_sp",out var free))record["freeSkillPoints"]=free;
        }
        var items=new List<JsonElement>();
        var itemIds=new HashSet<long>();
        var copies=new HashSet<long>();
        if(data.TryGetValue("assets",out var assets))
            foreach(var asset in assets.EnumerateArray()) {
                token.ThrowIfCancellationRequested();
                long item=Id(asset,"item_id");
                if(!itemIds.Add(item))throw new InvalidDataException("Duplicate ESI asset ID for "+who.Name+".");
                if(asset.TryGetProperty("is_blueprint_copy",out var copy)&&copy.ValueKind==JsonValueKind.True)copies.Add(item);
                items.Add(JsonSerializer.SerializeToElement(new {itemID=item,ownerID=who.Id,typeID=Id(asset,"type_id"),
                    locationID=Id(asset,"location_id"),locationFlag=Text(asset,"location_flag"),
                    locationType=Text(asset,"location_type"),quantity=asset.GetProperty("quantity").GetInt64(),
                    isSingleton=asset.GetProperty("is_singleton").GetBoolean()}));
            }
        var research=new Dictionary<long,JsonElement>();
        if(data.TryGetValue("blueprints",out var blueprints))
            foreach(var bp in blueprints.EnumerateArray()) {
                long id=Id(bp,"item_id");
                int quantity=bp.GetProperty("quantity").GetInt32();
                int runs=bp.GetProperty("runs").GetInt32();
                bool original=quantity!=-2 && !copies.Contains(id);
                research.Add(id,JsonSerializer.SerializeToElement(new {typeID=Id(bp,"type_id"),original,quantity,runs,
                    runsRemaining=original?-1:runs,materialEfficiency=bp.GetProperty("material_efficiency").GetInt32(),
                    timeEfficiency=bp.GetProperty("time_efficiency").GetInt32()}));
            }
        return new(who,JsonSerializer.SerializeToElement(record),skills,items,research,new()){
            RetailEndpoints=data,Unavailable=missing
        };
    }
}

