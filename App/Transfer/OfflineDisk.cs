using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using Microsoft.Win32;

namespace EveSharper.Transfer;

internal static class OfflineDisk
{
    static readonly string[] EngineRoots = [@"data\docker", @"docker", @"var\lib\docker", @"version-pack-data\community\docker", ""];
    internal static List<string> Locations()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var locations=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRoot(string root)
        {
            foreach(var relative in new[]{@"disk\docker_data.vhdx",@"data\ext4.vhdx",@"wsl\disk\docker_data.vhdx",@"wsl\data\ext4.vhdx"})
                locations.Add(Path.Combine(root,relative));
        }
        AddRoot(Path.Combine(local,@"Docker\wsl"));
        var settings=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),@"Docker\settings-store.json");
        if(File.Exists(settings))
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(settings));
            foreach(var property in doc.RootElement.EnumerateObject())
                if(property.Name.Equals("CustomWslDistroDir",StringComparison.OrdinalIgnoreCase) || property.Name.Equals("DiskImageLocation",StringComparison.OrdinalIgnoreCase))
                    if(property.Value.ValueKind==JsonValueKind.String && property.Value.GetString() is string dir && Path.IsPathFullyQualified(dir)) AddRoot(dir);
        }
        using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
        foreach(var name in key?.GetSubKeyNames() ?? [])
        {
            using var distro=key!.OpenSubKey(name);
            if(distro?.GetValue("DistributionName") as string=="docker-desktop-data" && distro.GetValue("BasePath") is string dir)
                locations.Add(Path.Combine(dir,"ext4.vhdx"));
        }
        return locations.Where(File.Exists).ToList();
    }
    // Refuse concurrent writers, dirty ext4, or a VHDX that needs log replay.
    // FileShare.Read also prevents a VM from mounting this disk writable during the read.
    static T WithFilesystem<T>(string file,Func<ExtFileSystem,T> read)
    {
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var disk=new DiscUtils.Vhdx.Disk(input,Ownership.None);
        bool IsExt(Stream volume)
        {
            if(volume.Length<2048) return false;
            volume.Position=1024;
            Span<byte> block=stackalloc byte[128];
            volume.ReadExactly(block);
            volume.Position=0;
            if(BinaryPrimitives.ReadUInt16LittleEndian(block[56..])!=0xef53) return false;
            var state=BinaryPrimitives.ReadUInt16LittleEndian(block[58..]);
            var flags=BinaryPrimitives.ReadUInt32LittleEndian(block[96..]);
            if((state & 3)!=1 || (flags & 4)!=0)
                throw new IOException("The Docker filesystem needs recovery. Use a cleanly shut down disk or a consistent save backup.");
            return true;
        }
        if(IsExt(disk.Content))
        {
            using var fs=new ExtFileSystem(disk.Content);
            return read(fs);
        }
        DiscUtils.Core.Formats.Register();
        foreach(var logical in new VolumeManager(disk).GetLogicalVolumes())
        {
            using var volume=logical.Open();
            if(!IsExt(volume)) continue;
            using var fs=new ExtFileSystem(volume);
            if(EngineRoots.Any(root=>fs.DirectoryExists(Path.Combine(root,"containers")))) return read(fs);
        }
        throw new IOException("No supported Docker ext4 data volume was found.");
    }
    internal static List<Source> Find(string file,Dictionary<string,string> installations,CancellationToken token) =>
        WithFilesystem(file,fs=>{
            var matches=new List<Source>();
            foreach(string root in EngineRoots)
            {
                var containers=Path.Combine(root,"containers");
                if(!fs.DirectoryExists(containers))continue;
                foreach(string container in fs.GetDirectories(containers))
                {
                    token.ThrowIfCancellationRequested();
                    var config=Path.Combine(container,"config.v2.json");
                    if(!fs.FileExists(config))continue;
                    using var stream=fs.OpenFile(config,FileMode.Open,FileAccess.Read);
                    using var doc=JsonDocument.Parse(stream);
                    var entry=doc.RootElement;
                    if(!entry.TryGetProperty("Config",out var conf) || !conf.TryGetProperty("Labels",out var labels) || labels.ValueKind!=JsonValueKind.Object
                        || !labels.TryGetProperty("com.docker.compose.service",out var service) || service.GetString()!="server"
                        || !labels.TryGetProperty("com.docker.compose.project.working_dir",out var folder) || folder.GetString() is not string path
                        || !installations.TryGetValue(Discovery.Canonical(path),out var version) || !entry.TryGetProperty("MountPoints",out var mounts))continue;
                    foreach(var dest in new[]{"/var/lib/evejs/gameStore","/var/lib/evejs"})
                    {
                        if(!mounts.TryGetProperty(dest,out var mount))continue;
                        var relative=dest.EndsWith("gameStore")?"gamestore.sqlite":@"gameStore\gamestore.sqlite";
                        if(mount.TryGetProperty("Type",out var type) && type.GetString()=="bind" && mount.TryGetProperty("Source",out var bind) && bind.GetString() is string host)
                        {
                            var local=Path.Combine(Discovery.Canonical(host),relative);
                            if(File.Exists(local))matches.Add(new(version+" · Bind mount",local));
                        }
                        else if(mount.TryGetProperty("Name",out var n) && n.GetString() is string name && Regex.IsMatch(name,@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]*\z"))
                        {
                            var sqlite=Path.Combine(root,"volumes",name,"_data",relative);
                            if(fs.FileExists(sqlite)) matches.Add(new(version+" · "+name,sqlite,Disk:file));
                        }
                        break;
                    }
                }
            }
            return matches;
        });
    internal static T Read<T>(Source source,Func<string,T> use,CancellationToken token)
    {
        var scratch=Directory.CreateTempSubdirectory("EveSharper-snapshot-");
        var db=Path.Combine(scratch.FullName,"gamestore.sqlite");
        try
        {
            WithFilesystem(source.Disk!,fs=>{
                if(fs.FileExists(source.Path+"-journal") && fs.GetFileLength(source.Path+"-journal")>0)
                    throw new IOException("The offline save has a rollback journal. Use a cleanly closed save.");
                foreach(var suffix in new[]{"","-wal"})
                {
                    token.ThrowIfCancellationRequested();
                    if(suffix!="" && !fs.FileExists(source.Path+suffix)) continue;
                    using var src=fs.OpenFile(source.Path+suffix,FileMode.Open,FileAccess.Read);
                    using var dst=new FileStream(db+suffix,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    var buffer=new byte[128*1024];
                    int count;
                    while((count=src.Read(buffer,0,buffer.Length))>0){token.ThrowIfCancellationRequested();dst.Write(buffer,0,count);}
                }
                return true;
            });
            return use(db);
        }
        finally
        {
            foreach(var suffix in new[]{"","-wal","-shm","-journal"}) File.Delete(db+suffix);
            scratch.Delete();
        }
    }
}
