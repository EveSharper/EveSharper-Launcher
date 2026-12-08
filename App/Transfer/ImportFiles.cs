using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace EveSharper.Transfer;

// A read-only view over a selected file's siblings, on disk or in a ZIP.
internal sealed class ImportFiles : IDisposable
{
    readonly ZipArchive? zip;
    readonly Dictionary<string,ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    readonly string root;
    long remainingJson = 256L << 20;
    public IEnumerable<string> Members => entries.Keys;
    public ImportFiles(string directory, string? archive, CancellationToken token)
    {
        root=directory;
        if(archive==null) return;
        zip=ZipFile.OpenRead(archive);
        try {
            if(zip.Entries.Count>500_000) throw new InvalidDataException("ZIP contains too many entries.");
            foreach(var entry in zip.Entries) {
                token.ThrowIfCancellationRequested();
                if(entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                string name=Relative(entry.FullName);
                if(!entries.TryAdd(name,entry)) throw new InvalidDataException("Ambiguous duplicate ZIP member: "+name);
            }
        } catch {zip.Dispose();throw;}
    }
    public static ImportFiles For(Source src,CancellationToken token) =>
        new(Path.GetDirectoryName(src.Path)!,src.Archive,token);
    public static string Member(Source src) => src.Archive==null ? Path.GetFileName(src.Path) : src.Path;
    public static string Relative(string name)
    {
        var path=name.Replace('\\','/');
        if(path.StartsWith('/') || path.Contains(':')) throw new InvalidDataException("Expected a relative export path.");
        var parts=path.Split('/').Where(p=>p!=".").ToArray();
        if(parts.Length==0 || parts.Any(p=>p is "" or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
            p.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new InvalidDataException("Invalid relative export path.");
        return string.Join('/',parts);
    }
    string Local(string name)
    {
        string path=root;
        foreach(string part in Relative(name).Split('/')) {
            path=Path.Combine(path,part);
            if((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("A linked export member was skipped.");
        }
        return path;
    }
    Stream? Open(string name,out long length)
    {
        length=0;
        if(zip!=null) {
            if(!entries.TryGetValue(Relative(name),out var entry)) return null;
            length=entry.Length;return entry.Open();
        }
        var path=Local(name);
        if(!File.Exists(path))return null;
        var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        length=stream.Length;return stream;
    }
    public byte[] Prefix(string name,int maxBytes)
    {
        using var stream=Open(name,out long length);
        if(stream==null)return [];
        byte[] bytes=new byte[(int)Math.Min(length,maxBytes)];
        stream.ReadExactly(bytes);
        return bytes;
    }
    static void Copy(Stream input,Stream output,long size,CancellationToken token)
    {
        var buffer=new byte[81920];
        long read=0;int count;
        while((count=input.Read(buffer))>0) {
            token.ThrowIfCancellationRequested();
            read+=count;
            if(read>size)throw new InvalidDataException("Member exceeds its declared size.");
            output.Write(buffer,0,count);
        }
        if(read!=size)throw new InvalidDataException("Incomplete export member.");
    }
    public JsonElement? Json(string name,CancellationToken token)
    {
        using var stream=Open(name,out long size);
        if(stream==null)return null;
        if(size>Math.Min(128L<<20,remainingJson))throw new InvalidDataException("Export JSON exceeds the supported read size.");
        remainingJson-=size;
        using var buffer=new MemoryStream((int)size);
        Copy(stream,buffer,size,token);
        buffer.Position=0;
        using var doc=JsonDocument.Parse(buffer);
        return doc.RootElement.Clone();
    }
    public T WithDatabase<T>(string name,Func<string,T> use,CancellationToken token)
    {
        var folder=Directory.CreateTempSubdirectory("EveSharper-import-");
        string path=Path.Combine(folder.FullName,"gamestore.sqlite");
        try {
            using var journal=Open(name+"-journal",out long journalSize);
            if(journalSize>0)throw new InvalidDataException("The zipped database contains a rollback journal. Export a clean save.");
            long remaining=8L<<30;
            foreach(string suffix in new[]{"","-wal"}) {
                using var input=Open(name+suffix,out long size);
                if(input==null) {
                    if(suffix=="")throw new InvalidDataException("Database missing from the ZIP.");
                    continue;
                }
                if(size>remaining)throw new InvalidDataException("Zipped save exceeds the supported read size.");
                remaining-=size;
                using var output=new FileStream(path+suffix,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                Copy(input,output,size,token);
            }
            return use(path);
        } finally {folder.Delete(recursive:true);}
    }
    public void Dispose()=>zip?.Dispose();
}

