using System.IO;
using System.Text.Json;

namespace EveSharper.Transfer;

// A save from another server: a gamestore.sqlite player save, from an installation folder, its Docker data mount or a ZIP.
// The names below are that server's own data (a key in its version file, its settings and its container's data folder),
// read exactly as that server writes them. This folder holds them and the save's SQLite readers; the rest of the importer
// names none of them.
internal static class ServerSaveData
{
    // config/version.json in an installation names the server's version under this key.
    public const string VersionKey = "evejsVersion";
    // A native installation's .env (or the environment) can move the save: to this file,
    public const string SaveFileSetting = "EVEJS_GAMESTORE_SQLITE_PATH";
    // to the folder beside the save's own folder,
    public const string SaveFolderSetting = "EVEJS_GAMESTORE_DATA_DIR";
    // or to a data folder that holds gameStore/gamestore.sqlite. The first one set is used, in this order.
    public const string DataRootSetting = "EVEJS_DATA_ROOT";
    public static readonly string[] PathSettings = [SaveFileSetting, SaveFolderSetting, DataRootSetting];
    // The server's container mounts its data at the data folder or straight at its gameStore folder; the deeper one first.
    public const string DataMount = "/var/lib/evejs";
    public const string SaveMount = "/var/lib/evejs/gameStore";
    public static readonly string[] DataMounts = [SaveMount, DataMount];

    // The installation's version from its config/version.json, or null.
    internal static string? VersionOf(string root)
    {
        var config=Path.Combine(root,"config","version.json");
        if(!File.Exists(config))return null;
        try {
            using var doc=JsonDocument.Parse(File.ReadAllText(config));
            return doc.RootElement.ValueKind==JsonValueKind.Object && doc.RootElement.TryGetProperty(VersionKey,out var version) &&
                version.ValueKind==JsonValueKind.String ? version.GetString() : null;
        } catch(JsonException) { return null; }
    }
}

internal sealed class ServerSaveFormat : IImportFormat
{
    public string Name=>"Server save";
    public bool MatchesFile(string name)=>name.Equals("gamestore.sqlite",StringComparison.OrdinalIgnoreCase);
    public string ArchiveName(ImportFiles files,string member,CancellationToken token)
    {
        var parts=member.Split('/');
        for(int n=parts.Length-1;n>=0;n--) {
            string prefix=n==0?"":string.Join('/',parts,0,n)+"/";
            var manifest=files.Json(prefix+"config/version.json",token);
            if(manifest is JsonElement {ValueKind:JsonValueKind.Object} root &&
                root.TryGetProperty(ServerSaveData.VersionKey,out var version) && version.ValueKind==JsonValueKind.String)
                return Name+" "+version.GetString();
        }
        return Name;
    }
    public void InspectFolder(string path,Dictionary<string,string> installations)
    {
        if(ServerSaveData.VersionOf(path) is string version) installations[path]=Name+" "+version;
        else if(Directory.Exists(Path.Combine(path,"server","src","gameStore")))installations[path]=Name+" · "+Path.GetFileName(path);
    }
    public Task<DiscoveryResult> ResolveFolders(Dictionary<string,string> installations,ProbeOptions? options,CancellationToken token)
        => Discovery.Installations(installations,token,options);
    public Task<List<Login>> Roster(Source source,CancellationToken token)=>Transfer.Roster(source,token);
    public Task<ImportPreview> Prepare(Source source,IReadOnlyList<Selection> selection,CancellationToken token)=>Transfer.Prepare(source,selection,token);
}
