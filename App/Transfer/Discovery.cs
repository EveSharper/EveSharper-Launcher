using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace EveSharper.Transfer;

internal sealed record Source(string Label, string Path, string? Image = null, string? Mount = null, string? Disk = null)
{
    public IImportFormat Format {get;init;} = ImportCatalog.EveJs;
    public string? Archive {get;init;}
    public string Location => Archive!=null ? Archive+" › "+Path : Disk!=null ? Disk+" › "+Path : Mount ?? Path;
    public override string ToString() => Label;
}
internal sealed record DiscoveryResult(List<Source> Sources, string Note);
internal sealed record ProbeOptions(bool EngineAvailable, IReadOnlyList<string> DiskLocations);
internal static class Discovery
{
    public static async Task<string> Docker(IEnumerable<string> args, string? input, CancellationToken token)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "docker.exe" : "docker") {UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardOutput=true, RedirectStandardError=true, RedirectStandardInput=true,
            StandardInputEncoding=new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8};
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start) ?? throw new IOException("Docker could not start.");
        using var reg = token.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) {} });
        var output = p.StandardOutput.ReadToEndAsync(token);
        var errors = p.StandardError.ReadToEndAsync(token);
        if (input != null) await p.StandardInput.WriteAsync(input.AsMemory(),token);
        p.StandardInput.Close();
        await p.WaitForExitAsync(token);
        string stdout = await output, stderr = await errors;
        if (p.ExitCode != 0) throw new IOException(stderr.Trim().Split('\n').LastOrDefault(s=>s.Length>0) ?? "Docker read failed.");
        return stdout;
    }
    internal static string Canonical(string path)
    {
        string translated = Regex.Replace(path, @"^/(?:run/desktop/mnt/host|host_mnt|mnt)/([A-Za-z])/", "$1:/");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(translated));
    }
    internal static string? VersionOf(string root)
    {
        var config=Path.Combine(root,"config","version.json");
        if(!File.Exists(config))return null;
        try {
            using var doc=JsonDocument.Parse(File.ReadAllText(config));
            return doc.RootElement.ValueKind==JsonValueKind.Object && doc.RootElement.TryGetProperty("evejsVersion",out var version) &&
                version.ValueKind==JsonValueKind.String ? version.GetString() : null;
        } catch(JsonException) { return null; }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool WaitNamedPipe(string name,uint timeout);
    static bool EngineIsRunning() => new[]{@"\\.\pipe\dockerDesktopLinuxEngine",@"\\.\pipe\docker_engine"}.Any(
        p=>WaitNamedPipe(p,1) || Marshal.GetLastWin32Error()==121);
    internal static async Task<DiscoveryResult> Installations(Dictionary<string,string> roots,CancellationToken token,ProbeOptions? options)
    {
        var sources = new List<Source>();
        var notes=new List<string>();
        foreach(var repeated in roots.ToArray().GroupBy(pair=>pair.Value).Where(g=>g.Count()>1))
            foreach(var pair in repeated)roots[pair.Key]=pair.Value+" · "+new DirectoryInfo(pair.Key).Name;
        var projects=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (install,label) in roots)
        {
            try { AddNative(install,label,sources); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
            { notes.Add(label+" · "+ex.Message); }
            if(new[]{"compose.yaml","compose.yml","docker-compose.yml","docker-compose.yaml"}.Any(f=>File.Exists(Path.Combine(install,f))))
                projects[install]=label;
        }
        if(projects.Count>0)
        {
            bool online=options?.EngineAvailable ?? EngineIsRunning();
            if(online)
                try {await AddOnline(projects,sources,token);}
                catch(Exception ex) when(!token.IsCancellationRequested && ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
                {online=false; notes.Add("Docker connection unavailable.");}
            if(!online)
            {
                try
                {
                    foreach(var disk in options?.DiskLocations ?? OfflineDisk.Locations())
                    {
                        token.ThrowIfCancellationRequested();
                        try {sources.AddRange(OfflineDisk.Find(disk,projects,token));}
                        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or InvalidDataException or NotImplementedException or ArgumentException)
                        { notes.Add("Offline Docker disk could not be read: "+ex.Message); }
                    }
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
                {notes.Add("Docker disk location could not be read: "+ex.Message);}
            }
        }
        return new(sources.DistinctBy(s=>(s.Disk,s.Mount,s.Path)).ToList(),string.Join(" ",notes.Distinct()));
    }
    static void AddNative(string root,string label,List<Source> sources)
    {
        var candidates = new List<string> {"_local/gameStore/gamestore.sqlite", "_local/newDatabase/gamestore.sqlite",
            "gameStore/gamestore.sqlite", "gamestore.sqlite", "server/src/gameStore/gamestore.sqlite"};
        // Native installers can redirect the data folder. Read only the two path settings.
        if (Directory.Exists(Path.Combine(root,"server","src","gameStore")))
        {
            var settings=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var env=Path.Combine(root,".env");
            if (File.Exists(env))
                foreach (var line in File.ReadLines(env))
                {
                    var m=Regex.Match(line,@"^\s*(?:export\s+)?(EVEJS_GAMESTORE_SQLITE_PATH|EVEJS_GAMESTORE_DATA_DIR|EVEJS_DATA_ROOT)\s*=\s*(.+?)\s*$");
                    if (m.Success) settings[m.Groups[1].Value]=m.Groups[2].Value.Trim().Trim('\'','"');
                }
            foreach(var key in new[]{"EVEJS_GAMESTORE_SQLITE_PATH","EVEJS_GAMESTORE_DATA_DIR","EVEJS_DATA_ROOT"})
            {
                var location=Environment.GetEnvironmentVariable(key) ?? settings.GetValueOrDefault(key);
                if(string.IsNullOrWhiteSpace(location) || location.StartsWith('/') || location.Contains('$')) continue;
                var dir=Path.GetFullPath(location,root);
                string candidate=key=="EVEJS_GAMESTORE_SQLITE_PATH"?dir:key=="EVEJS_DATA_ROOT"?Path.Combine(dir,"gameStore","gamestore.sqlite"):Path.Combine(dir,"..","gamestore.sqlite");
                candidates.Add(candidate);
                break;
            }
        }
        foreach (string relative in candidates)
        {
            var path = Path.GetFullPath(Path.Combine(root,relative));
            if (File.Exists(path) && !sources.Any(s=>StringComparer.OrdinalIgnoreCase.Equals(s.Path,path)))
                sources.Add(new Source(label + " · Native" + (sources.Any(s=>s.Label.StartsWith(label+" · Native",StringComparison.Ordinal)) ? " · "+relative : ""),path));
        }
    }
    static async Task AddOnline(Dictionary<string,string> projects,List<Source> sources,CancellationToken token)
    {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
                const string label = "com.docker.compose.project.working_dir";
                string found = await Docker(["ps","-a","--filter","label=com.docker.compose.service=server","--format",
                    "{{.ID}}\t{{.Label \"" + label + "\"}}"], null,timeout.Token);
                foreach (string line in found.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = line.TrimEnd('\r').Split('\t',2);
                    if (parts.Length != 2 || parts[1].Length == 0 || !projects.TryGetValue(Canonical(parts[1]),out var labelName)) continue;
                    string metadata = await Docker(["inspect","--format","{{.Image}}\t{{json .Mounts}}",parts[0]],null,timeout.Token);
                    string[] info = metadata.Trim().Split('\t',2);
                    using var mounts = JsonDocument.Parse(info[1]);
                    var dataMounts=mounts.RootElement.EnumerateArray().Where(m=>m.GetProperty("Destination").GetString()?.TrimEnd('/') is "/var/lib/evejs" or "/var/lib/evejs/gameStore")
                        .OrderByDescending(m=>m.GetProperty("Destination").GetString()!.Length).Take(1);
                    foreach (var mount in dataMounts)
                    {
                        var dest = mount.GetProperty("Destination").GetString()?.TrimEnd('/');
                        if (dest is not ("/var/lib/evejs" or "/var/lib/evejs/gameStore")) continue;
                        var type = mount.GetProperty("Type").GetString();
                        if (type is not ("volume" or "bind")) continue;
                        var name = mount.GetProperty(type == "volume" ? "Name" : "Source").GetString()!;
                        if(type=="bind")
                        {
                            var path=Path.Combine(Canonical(name),dest.EndsWith("/gameStore")?"gamestore.sqlite":@"gameStore\gamestore.sqlite");
                            if(File.Exists(path)) {sources.Add(new Source(labelName+" · Bind mount",path));continue;}
                        }
                        // Quote the CSV field for Docker's --mount parser, including paths with commas.
                        string field = "\"source=" + name.Replace("\"","\"\"") + "\"";
                        string spec = $"type={type},{field},target=/source,readonly" + (type == "volume" ? ",volume-nocopy" : "");
                        if (sources.All(s=>s.Mount != spec))
                            sources.Add(new Source(labelName+" · " + name, dest.EndsWith("/gameStore") ? "/source/gamestore.sqlite" : "/source/gameStore/gamestore.sqlite",info[0],spec));
                    }
                }
    }
}
