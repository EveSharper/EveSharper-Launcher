using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveSharper.Launcher;

// The archive download against a local server that serves Range like archive.org (a redirect to a data node, then 206s):
// parts arrive over several connections and assemble the exact bytes, a stopped download resumes with only the parts it
// lacks, a server that ignores Range is read with one stream, a part changed on disk after it was downloaded is found by
// the checksum and only that part is downloaded again, failed parts are retried, an earlier launcher's partial download
// is reused after its end is checked, and progress reports bytes, speed and time left at least every second. With pinned
// chunks a damaged chunk is downloaded again as soon as it is found, from the next source when one keeps sending it
// damaged, dead sources are left, and the whole-file check finds a damaged chunk among reused parts. An archive.org-shaped
// source downloads from both data nodes its metadata names at once, the faster node sends more parts, a failing node is
// left for the other, and metadata that cannot be read leaves the download on the source's own URL. An extra data node
// joins the named ones only when its size and ETag match theirs, and is left for them when it fails or sends a part of a
// damaged chunk, with the download completing.
internal static class ArchiveDownloadChecks
{
    const int Part = 1 << 20;
    static readonly byte[] Data = Fill(10 * Part + 12345);
    static readonly string Sha = Convert.ToHexString(SHA256.HashData(Data));

    static byte[] Fill(int length)
    {
        var bytes = new byte[length];
        new Random(3724492).NextBytes(bytes);
        return bytes;
    }

    internal static async Task Run(string root)
    {
        await Parallel(Folder(root, "parallel"));
        await Resume(Folder(root, "resume"));
        await NoRange(Folder(root, "no-range"));
        await ChangedOnDisk(Folder(root, "changed"));
        await Retries(Folder(root, "retries"));
        await EarlierPartial(Folder(root, "earlier"));
        await Progress(Folder(root, "progress"));
        await DamagedChunk(Folder(root, "damaged-chunk"));
        await NextSource(Folder(root, "next-source"));
        await DeadSources(Folder(root, "dead-sources"));
        await ReusedChunk(Folder(root, "reused-chunk"));
        await BothNodes(Folder(root, "both-nodes"));
        await FasterNode(Folder(root, "faster-node"));
        await FailingNode(Folder(root, "failing-node"));
        await NoMetadata(Folder(root, "no-metadata"));
        await ExtraNode(Folder(root, "extra-node"));
        await ExtraNodeFails(Folder(root, "extra-node-fails"));
        await ExtraNodeDamaged(Folder(root, "extra-node-damaged"));
        if (PlayerAssets.Client.Sources is not [{ Host: "archive.org" }, ..] || PlayerAssets.Client.Chunks is { ChunkBytes: not 268435456 })
            throw new Exception("The embedded client-archive.json did not give the client its archive.org source.");
        if (PlayerAssets.Client.ExtraNodes is not [{ Scheme: "https", Host: "dn711207.ca.archive.org" }])
            throw new Exception("The embedded client-archive.json did not give the client archive.org's extra data node.");
    }

    static string Folder(string root, string name) => Directory.CreateDirectory(Path.Combine(root, "download-" + name)).FullName;

    static ArchiveDownload Downloader(int connections = 4, ChunkList? chunks = null, HttpClient? http = null, IReadOnlyList<Uri>? extraNodes = null) =>
        new(http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
        {
            Connections = connections, PartBytes = Part, ReportEvery = TimeSpan.FromMilliseconds(50),
            Stall = TimeSpan.FromSeconds(10), Backoff = _ => TimeSpan.FromMilliseconds(10), Chunks = chunks, ExtraNodes = extraNodes ?? [],
            ExtraProbeWait = TimeSpan.FromMilliseconds(500)
        };

    // The served file's pinned chunks: two parts each, the last one shorter.
    const int ChunkBytes = 2 * Part;
    static readonly ChunkList Chunks = new(ChunkBytes, Enumerable.Range(0, (Data.Length + ChunkBytes - 1) / ChunkBytes)
        .Select(chunk => Convert.ToHexString(SHA256.HashData(Data.AsSpan(chunk * ChunkBytes, Math.Min(ChunkBytes, Data.Length - chunk * ChunkBytes))))).ToList());

    static Task Fetch(ArchiveDownload download, RangeServer server, string target, CancellationToken token = default,
        Action<DownloadProgress>? progress = null, List<string>? status = null) =>
        Fetch(download, [server.Url], target, token, progress, status);

    static Task Fetch(ArchiveDownload download, IReadOnlyList<Uri> sources, string target, CancellationToken token = default,
        Action<DownloadProgress>? progress = null, List<string>? status = null) =>
        download.Fetch(sources, target, Data.Length, Sha, progress ?? (_ => { }), message => { if (status != null) lock (status) status.Add(message); }, token);

    static int Asked(RangeServer server, int part) => server.Requests.Count(r => r.From == (long)part * Part && r.To > r.From && r.Status == 206);

    // A chunk that comes in damaged is found as soon as its parts are in, and only its parts are downloaded again,
    // before the whole-file check.
    static async Task DamagedChunk(string folder)
    {
        using var server = new RangeServer(Data);
        server.Corrupt[4L * Part] = 1;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(chunks: Chunks), server, target, status: status);
        Same(target, "Download with a damaged chunk");
        if (!status.Any(s => s.StartsWith("Chunk 3 of file.zip from ") && s.Contains("does not match its pinned checksum")))
            throw new Exception("The damaged chunk was not found when its parts came in: " + string.Join(" | ", status));
        if (status.Any(s => s.Contains("does not match its pinned checksum because")))
            throw new Exception("The damaged chunk was left for the whole-file check: " + string.Join(" | ", status));
        if (Enumerable.Range(0, 11).Any(part => Asked(server, part) != (part is 4 or 5 ? 2 : 1)))
            throw new Exception("Other parts than the damaged chunk's two were downloaded again: " + string.Join(",", Enumerable.Range(0, 11).Select(part => Asked(server, part))));
        if (server.Served != Data.Length + 1 + ChunkBytes)
            throw new Exception($"Repairing one damaged chunk fetched {server.Served} bytes; {Data.Length + 1 + ChunkBytes} were needed.");
    }

    // A source that keeps sending a damaged chunk: the chunk comes again from the next source, which is asked only then.
    static async Task NextSource(string folder)
    {
        using var bad = new RangeServer(Data);
        using var good = new RangeServer(Data);
        bad.Corrupt[4L * Part] = int.MaxValue;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(chunks: Chunks), [bad.Url, good.Url], target, status: status);
        Same(target, "Download with a source that sends a damaged chunk");
        if (good.Served != 1 + ChunkBytes || Asked(good, 4) != 1 || Asked(good, 5) != 1)
            throw new Exception($"The second source sent {good.Served} bytes; only its probe and the damaged chunk ({1 + ChunkBytes} bytes) were needed.");
        if (!status.Any(s => s.Contains("downloading it again from the next source")))
            throw new Exception("Moving the damaged chunk to the next source was not reported: " + string.Join(" | ", status));
    }

    // A source that cannot be reached and one whose parts keep failing are left; the third source sends the whole file.
    static async Task DeadSources(string folder)
    {
        using var unreachable = new RangeServer(Data);
        using var failing = new RangeServer(Data) { FailParts = true };
        using var good = new RangeServer(Data);
        unreachable.Fail[0] = int.MaxValue;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(chunks: Chunks), [unreachable.Url, failing.Url, good.Url], target, status: status);
        Same(target, "Download past two dead sources");
        if (status.Count(s => s.StartsWith("Stopped downloading file.zip from ")) != 2)
            throw new Exception("The two dead sources were not reported as left: " + string.Join(" | ", status));
        if (unreachable.Served != 0 || failing.Served != 1 || good.Served != Data.Length + 1)
            throw new Exception($"The sources sent {unreachable.Served}, {failing.Served} and {good.Served} bytes; 0, 1 and {Data.Length + 1} were expected.");
    }

    // An earlier launcher's partial download with a byte changed in its middle: the whole-file check finds the damaged chunk
    // and downloads only its parts again, not every reused part.
    static async Task ReusedChunk(string folder)
    {
        using var server = new RangeServer(Data);
        string target = Path.Combine(folder, "file.zip");
        var earlier = Data.AsSpan(0, 6 * Part).ToArray();
        earlier[Part + 99] ^= 0x5A;
        File.WriteAllBytes(Path.Combine(folder, "file.zip." + Guid.NewGuid().ToString("N") + ".partial"), earlier);
        var status = new List<string>();
        await Fetch(Downloader(chunks: Chunks), server, target, status: status);
        Same(target, "Download reusing an earlier partial download with a damaged chunk");
        if (!status.Any(s => s.Contains("1 of its chunks do not match theirs")))
            throw new Exception("The whole-file check did not name the damaged chunk: " + string.Join(" | ", status));
        // Part 5 is compared with the server, parts 6 to 10 are missing, and the second round fetches chunk 1 (parts 0 and 1).
        long expected = 1 + Part + (Data.Length - 6L * Part) + 1 + ChunkBytes;
        if (server.Served != expected)
            throw new Exception($"Repairing the damaged reused chunk fetched {server.Served} bytes; {expected} were needed.");
    }

    // An archive.org-shaped source: the item's metadata on the main server names two data nodes, each its own server and
    // giving the file the same ETag. Extra: a third data node the metadata does not name, serving extraData (the file by
    // default) with that ETag; the download uses it only when it is given ExtraUrl.
    sealed class Item : IDisposable
    {
        internal const string ETag = "\"6b106890-7ba6d6649\"";
        internal readonly RangeServer Main = new(Data), D1 = new(Data), D2 = new(Data), Extra;
        internal Uri Url => new($"http://127.0.0.1:{Main.Port}/download/item/file.zip");
        internal Uri ExtraUrl => new($"http://127.0.0.1:{Extra.Port}{RangeServer.Node}");

        internal Item(bool metadata = true, byte[]? extraData = null)
        {
            Extra = new(extraData ?? Data);
            if (metadata) Main.Metadata = $$"""{"d1":"127.0.0.1:{{D1.Port}}","d2":"127.0.0.1:{{D2.Port}}","dir":"/node"}""";
            D1.Together = D2.Together = new RangeServer.Concurrency();
            D1.ETag = D2.ETag = Extra.ETag = ETag;
        }

        public void Dispose() { Main.Dispose(); D1.Dispose(); D2.Dispose(); Extra.Dispose(); }
    }

    static int Parts(RangeServer server) => server.Requests.Count(r => r.Status == 206 && r.To > r.From);

    // Both data nodes the metadata names send parts at the same time, and the main server sends none.
    static async Task BothNodes(string folder)
    {
        using var item = new Item();
        item.D1.ChunkDelay = item.D2.ChunkDelay = TimeSpan.FromMilliseconds(5);
        string target = Path.Combine(folder, "file.zip");
        await Fetch(Downloader(connections: 2, chunks: Chunks), [item.Url], target);
        Same(target, "Download from both data nodes");
        if (Parts(item.D1) == 0 || Parts(item.D2) == 0 || Parts(item.Main) != 0 || item.D1.Together!.Most < 3)
            throw new Exception($"The parts came {Parts(item.D1)} from d1, {Parts(item.D2)} from d2 and {Parts(item.Main)} from the main server, at most {item.D1.Together!.Most} at once over both nodes.");
        if (item.D1.Served + item.D2.Served != Data.Length + 2)
            throw new Exception($"The two nodes sent {item.D1.Served + item.D2.Served} bytes for a {Data.Length}-byte file and their two probes.");
    }

    // A node that takes 1.5 s per part sends only the parts its connections took first; the fast node sends the rest.
    static async Task FasterNode(string folder)
    {
        using var item = new Item();
        item.D2.ChunkDelay = TimeSpan.FromMilliseconds(100);
        string target = Path.Combine(folder, "file.zip");
        await Fetch(Downloader(connections: 2, chunks: Chunks), [item.Url], target);
        Same(target, "Download from a fast and a slow data node");
        if (Parts(item.D1) < 8 || Parts(item.D2) > 3)
            throw new Exception($"The fast node sent {Parts(item.D1)} of the 11 parts and the slow one {Parts(item.D2)}; the fast one should send at least 8.");
    }

    // A node whose parts keep failing is left and the other node sends the whole file; the download does not fail.
    static async Task FailingNode(string folder)
    {
        using var item = new Item();
        item.D1.FailParts = true;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(connections: 2, chunks: Chunks), [item.Url], target, status: status);
        Same(target, "Download past a failing data node");
        if (!status.Any(s => s.StartsWith($"Stopped downloading file.zip from 127.0.0.1:{item.D1.Port}: ") && s.EndsWith($"Going on from 127.0.0.1:{item.D2.Port}.")))
            throw new Exception("Leaving the failing node for the other was not reported: " + string.Join(" | ", status));
        if (item.D1.Served != 1 || item.D2.Served != Data.Length + 1 || Parts(item.Main) != 0)
            throw new Exception($"The failing node sent {item.D1.Served} bytes, the good one {item.D2.Served} and the main server {Parts(item.Main)} parts.");
    }

    // Metadata that cannot be read leaves the download on the source's own URL, as before.
    static async Task NoMetadata(string folder)
    {
        using var item = new Item(metadata: false);
        string target = Path.Combine(folder, "file.zip");
        await Fetch(Downloader(connections: 2, chunks: Chunks), [item.Url], target);
        Same(target, "Download without metadata");
        if (item.Main.Served != Data.Length + 1 || item.D1.Served != 0 || item.D2.Served != 0)
            throw new Exception($"Without metadata the source's URL sent {item.Main.Served} bytes and the nodes {item.D1.Served} and {item.D2.Served}.");
        if (!item.Main.Requests.Any(r => r.Path == "/metadata/item" && r.Status == 503))
            throw new Exception("The download did not ask for the item's metadata.");
    }

    // An extra node is probed and used only when it reports the named nodes' size and ETag: one with another size or
    // another ETag, or one that does not answer its probe, sends no part and is not mentioned to the player, and one that
    // matches sends parts beside them. One that does not answer holds the start for ExtraProbeWait (0.5 s), not Stall (10 s).
    static async Task ExtraNode(string folder)
    {
        var cases = new (string What, byte[] Served, string ETag, bool Hang, bool Used)[] {
            ("another size", Fill(Data.Length + 1), Item.ETag, false, false), ("another ETag", Data, "\"6b106890-0\"", false, false),
            ("no answer", Data, Item.ETag, true, false), ("the same file", Data, Item.ETag, false, true) };
        for (int i = 0; i < cases.Length; i++)
        {
            var (what, served, etag, hang, used) = cases[i];
            using var item = new Item(extraData: served);
            (item.Extra.ETag, item.Extra.Hang) = (etag, hang);
            item.D1.ChunkDelay = item.D2.ChunkDelay = item.Extra.ChunkDelay = TimeSpan.FromMilliseconds(5);
            string target = Path.Combine(folder, $"file{i}.zip");
            var status = new List<string>();
            var clock = Stopwatch.StartNew();
            await Fetch(Downloader(connections: 2, chunks: Chunks, extraNodes: [item.ExtraUrl]), [item.Url], target, status: status);
            Same(target, $"Download beside an extra node with {what}");
            if (clock.Elapsed > TimeSpan.FromSeconds(5))
                throw new Exception($"The download beside an extra node with {what} took " + Numbers.Text($"{clock.Elapsed.TotalSeconds:F1} s."));
            if (!item.Extra.Requests.Any(r => r.From == 0 && r.To == 0 && r.Status == (hang ? 0 : 206)))
                throw new Exception($"The extra node with {what} was not probed.");
            if (Parts(item.Extra) > 0 != used || Parts(item.D1) == 0 || Parts(item.D2) == 0)
                throw new Exception($"The extra node with {what} sent {Parts(item.Extra)} parts and the named nodes {Parts(item.D1)} and {Parts(item.D2)}; the extra node should {(used ? "" : "not ")}send parts.");
            if (status.Any(s => s.Contains($"127.0.0.1:{item.Extra.Port}")))
                throw new Exception($"The extra node with {what} was mentioned to the player: " + string.Join(" | ", status));
        }
    }

    // An extra node that sends its first two parts and then fails every part is left for the named nodes, and the download
    // completes. The named nodes take a second or more per part, so the extra node's connections are back for more parts
    // while the named nodes still send their first.
    static async Task ExtraNodeFails(string folder)
    {
        using var item = new Item();
        item.D1.ChunkDelay = item.D2.ChunkDelay = TimeSpan.FromMilliseconds(50);
        item.Extra.FailPartsAfter = 2;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(connections: 2, chunks: Chunks, extraNodes: [item.ExtraUrl]), [item.Url], target, status: status);
        Same(target, "Download past an extra node that failed midway");
        if (Parts(item.Extra) != 2 || !item.Extra.Requests.Any(r => r.Status == 503))
            throw new Exception($"The extra node sent {Parts(item.Extra)} parts before failing and failed {item.Extra.Requests.Count(r => r.Status == 503)} times.");
        if (!status.Any(s => s.StartsWith($"Stopped downloading file.zip from 127.0.0.1:{item.Extra.Port}: ") &&
                s.EndsWith($"Going on from 127.0.0.1:{item.D1.Port} and 127.0.0.1:{item.D2.Port}.")))
            throw new Exception("Leaving the failing extra node for the named nodes was not reported: " + string.Join(" | ", status));
    }

    // An extra node that sends a damaged part is left at once when its chunk does not match the pinned checksum, and the
    // chunk comes again from the named nodes; the download completes although the extra node damages every part it sends.
    static async Task ExtraNodeDamaged(string folder)
    {
        using var item = new Item();
        for (int part = 0; part * Part < Data.Length; part++) item.Extra.Corrupt[(long)part * Part] = int.MaxValue;
        item.D1.ChunkDelay = item.D2.ChunkDelay = item.Extra.ChunkDelay = TimeSpan.FromMilliseconds(5);
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(connections: 2, chunks: Chunks, extraNodes: [item.ExtraUrl]), [item.Url], target, status: status);
        Same(target, "Download past an extra node that sends damaged parts");
        if (Parts(item.Extra) == 0)
            throw new Exception("The extra node sent no part.");
        if (!status.Any(s => s.StartsWith($"Stopped downloading file.zip from 127.0.0.1:{item.Extra.Port}: Chunk ") &&
                s.Contains("with a part from it does not match its pinned checksum.") && s.EndsWith($"Going on from 127.0.0.1:{item.D1.Port} and 127.0.0.1:{item.D2.Port}.")))
            throw new Exception("Leaving the extra node that sent a damaged chunk was not reported: " + string.Join(" | ", status));
    }

    static void Same(string path, string what)
    {
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(Data)) throw new Exception($"{what}: the downloaded file differs from the served bytes.");
        if (File.Exists(ArchiveDownload.PartialPath(path)) || File.Exists(ArchiveDownload.StatePath(path)))
            throw new Exception($"{what}: the partial file or its state was left behind.");
    }

    // Stops a download once it has stored at least 40% and returns which parts its state records as missing.
    static async Task<int[]> Stopped(RangeServer server, string target)
    {
        server.ChunkDelay = TimeSpan.FromMilliseconds(20);
        var connections = new ClientConnections();
        var http = connections.Client();
        using var cancel = new CancellationTokenSource();
        try
        {
            await Fetch(Downloader(http: http), server, target, cancel.Token, done => { if (done.Done >= Data.Length * 4L / 10) cancel.Cancel(); });
            throw new Exception("The download was not stopped.");
        }
        catch (OperationCanceledException) { }
        server.ChunkDelay = TimeSpan.Zero;
        // A stopped download has closed every connection it asked for a part on by the time it returns; read from the
        // connections themselves, so no clock decides it. (A connection the handler was still opening when the download
        // stopped goes to its pool unasked; the server sends nothing on it.)
        if (connections.Asked is { Count: > 0 } open)
            throw new Exception($"The server still sends to a stopped download: {open.Count} of the connections it asked on are open.");
        http.Dispose();
        // The server's answers on those connections end before the next run's bytes are counted: awaited as the server's
        // own signal that each of them has ended, never polled against a deadline.
        await server.Ended(connections.Ports);
        if (!File.Exists(ArchiveDownload.PartialPath(target)) || !File.Exists(ArchiveDownload.StatePath(target)))
            throw new Exception("A stopped download did not keep its partial file and state.");
        var blocks = JsonDocument.Parse(File.ReadAllBytes(ArchiveDownload.StatePath(target))).RootElement.GetProperty("Blocks");
        var missing = blocks.EnumerateArray().Select((block, part) => (block, part)).Where(p => p.block.ValueKind == JsonValueKind.Null).Select(p => p.part).ToArray();
        if (missing.Length is 0 or 11) throw new Exception($"A stopped download recorded {11 - missing.Length} of 11 parts.");
        return missing;
    }

    static long Length(int part) => Math.Min(Part, Data.Length - (long)part * Part);

    static async Task Parallel(string folder)
    {
        using var server = new RangeServer(Data) { ChunkDelay = TimeSpan.FromMilliseconds(5) };
        string target = Path.Combine(folder, "file.zip");
        await Fetch(Downloader(), server, target);
        Same(target, "Parallel download");
        if (server.MostAtOnce < 3) throw new Exception($"The parts were downloaded over {server.MostAtOnce} connection at a time.");
        var parts = server.Requests.Where(r => r.Status == 206 && r.To > r.From).ToList();
        if (parts.Count != 11 || parts.Select(r => r.From).Distinct().Count() != 11)
            throw new Exception($"The download asked for {parts.Count} parts; the file has 11.");
        if (server.Requests.Count(r => r.Path == RangeServer.Archive) != 1)
            throw new Exception("The parts did not go straight to the data node the archive redirected to.");
        if (server.Served != Data.Length + 1) throw new Exception($"The parallel download fetched {server.Served} bytes for a {Data.Length}-byte file.");
    }

    static async Task Resume(string folder)
    {
        using var server = new RangeServer(Data);
        string target = Path.Combine(folder, "file.zip");
        int[] missing = await Stopped(server, target);
        long before = server.Served;
        await Fetch(Downloader(), server, target);
        Same(target, "Resumed download");
        long expected = missing.Sum(Length) + 1;
        if (server.Served - before != expected)
            throw new Exception($"The resumed download fetched {server.Served - before} bytes; only the {missing.Length} missing parts ({expected - 1} bytes) were needed.");
    }

    static async Task NoRange(string folder)
    {
        using var server = new RangeServer(Data) { HonourRange = false };
        string target = Path.Combine(folder, "file.zip");
        await Fetch(Downloader(), server, target);
        Same(target, "Download from a server without Range");
        if (server.Requests.Count(r => r.Path == RangeServer.Node) != 1 || server.Served != Data.Length)
            throw new Exception($"A server without Range was read with {server.Requests.Count} requests and {server.Served} bytes, not one stream.");
    }

    static async Task ChangedOnDisk(string folder)
    {
        using var server = new RangeServer(Data);
        string target = Path.Combine(folder, "file.zip");
        int[] missing = await Stopped(server, target);
        int changed = Enumerable.Range(0, 11).First(part => !missing.Contains(part));
        using (var partial = File.OpenHandle(ArchiveDownload.PartialPath(target), FileMode.Open, FileAccess.ReadWrite))
        {
            long at = (long)changed * Part + 777;
            var one = new byte[1];
            RandomAccess.Read(partial, one, at);
            one[0] ^= 0x5A;
            RandomAccess.Write(partial, one, at);
        }
        long before = server.Served;
        int askedBefore = server.Requests.Count(r => r.From == (long)changed * Part && r.To > r.From && r.Status == 206);
        var status = new List<string>();
        await Fetch(Downloader(), server, target, status: status);
        Same(target, "Download with a part changed on disk");
        if (!status.Any(s => s.Contains("changed on disk")))
            throw new Exception("The checksum failure did not name a part changed on disk: " + string.Join(" | ", status));
        if (server.Requests.Count(r => r.From == (long)changed * Part && r.To > r.From && r.Status == 206) != askedBefore + 1)
            throw new Exception("The part changed on disk was not downloaded again exactly once.");
        long expected = missing.Sum(Length) + Length(changed) + 2;
        if (server.Served - before != expected)
            throw new Exception($"Repairing one changed part fetched {server.Served - before} bytes; {expected} were needed.");
    }

    static async Task Retries(string folder)
    {
        using var server = new RangeServer(Data);
        server.Fail[2L * Part] = 2;
        server.Drop[3L * Part] = 1;
        string target = Path.Combine(folder, "file.zip");
        var status = new List<string>();
        await Fetch(Downloader(), server, target, status: status);
        Same(target, "Download with failing parts");
        if (server.Requests.Count(r => r.From == 2L * Part) != 3 || server.Requests.Count(r => r.From == 3L * Part) != 2)
            throw new Exception("A failed part was not retried until it arrived.");
        if (!status.Any(s => s.Contains("trying again"))) throw new Exception("A retry was not reported.");
    }

    static async Task EarlierPartial(string folder)
    {
        using var server = new RangeServer(Data);
        string target = Path.Combine(folder, "file.zip");
        // Launcher 0.3.0's partial: the start of the file, written in order, whose last 1.5 MB never reached the disk.
        var earlier = Data.AsSpan(0, 6 * Part + Part / 2).ToArray();
        Array.Clear(earlier, 5 * Part, earlier.Length - 5 * Part);
        string reused = Path.Combine(folder, "file.zip." + Guid.NewGuid().ToString("N") + ".partial");
        string stale = Path.Combine(folder, "file.zip." + Guid.NewGuid().ToString("N") + ".partial");
        string running = Path.Combine(folder, "file.zip." + Guid.NewGuid().ToString("N") + ".partial");
        File.WriteAllBytes(reused, earlier);
        File.WriteAllBytes(stale, Data.AsSpan(0, Part).ToArray());
        File.WriteAllBytes(running, Data.AsSpan(0, 8 * Part).ToArray());
        var status = new List<string>();
        using (File.Open(running, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // A running earlier launcher still writes this one.
        {
            if (ArchiveDownload.OnDisk(target) != 8 * Part) throw new Exception("The bytes already on disk were not counted.");
            await Fetch(Downloader(), server, target, status: status);
        }
        Same(target, "Download reusing an earlier partial download");
        if (File.Exists(reused) || File.Exists(stale) || !File.Exists(running))
            throw new Exception("The earlier partial downloads were not taken over, cleaned up and left alone as they should.");
        if (!status.Any(s => s.StartsWith("Reusing "))) throw new Exception("Reusing the earlier download was not reported.");
        // Parts 5 (zeros) and 4 (the first that matches) are compared with the server; parts 6 to 10 are missing.
        long expected = 1 + 2L * Part + (Data.Length - 6L * Part);
        if (server.Served != expected)
            throw new Exception($"Reusing the earlier partial download fetched {server.Served} bytes; {expected} were needed.");
    }

    // Through PlayerAssets.Obtain with its own settings: the status line names bytes, speed and time left every second.
    static async Task Progress(string folder)
    {
        using var server = new RangeServer(Data) { ChunkDelay = TimeSpan.FromMilliseconds(150) };
        var lines = new List<(double Seconds, string Line)>();
        var clock = Stopwatch.StartNew();
        string path = await PlayerAssets.Obtain(new PlayerAssets.Archive("file.zip", Data.Length, Sha, server.Url.ToString()), folder, null,
            new Lines(line => { lock (lines) lines.Add((clock.Elapsed.TotalSeconds, line)); }), default);
        Same(path, "Download through Obtain");
        var shown = lines.Where(l => l.Line.StartsWith("Downloading file.zip · ")).ToList();
        if (clock.Elapsed.TotalSeconds < 2.5) throw new Exception($"The progress check ran {clock.Elapsed.TotalSeconds:F1} s; it needs at least 2.5 s.");
        var gaps = shown.Zip(shown.Skip(1), (a, b) => b.Seconds - a.Seconds).ToList();
        if (shown.Count < 3 || gaps.Max() > 1.3)
            throw new Exception($"Progress was shown {shown.Count} times, at most {gaps.DefaultIfEmpty(99).Max():F1} s apart.");
        if (!shown.Any(l => l.Line.Contains(Numbers.Text($" of {Data.Length / 1e6:F1} MB · ")) && l.Line.Contains(" MB/s · ") && l.Line.EndsWith(" s left")))
            throw new Exception("No progress line named the bytes done of the total, the speed and the time left: " + shown[^1].Line);
        if (!shown[^1].Line.Contains(Numbers.Text($"{Data.Length / 1e6:F1} of {Data.Length / 1e6:F1} MB")) || shown[^1].Line.EndsWith(" left")) throw new Exception("The last progress line was not the whole file: " + shown[^1].Line);
    }

    sealed class Lines(Action<string> add) : IProgress<string>
    {
        public void Report(string value) => add(value);
    }

    // A minimal HTTP/1.1 server: /download/file.zip redirects to /node/file.zip, which serves the bytes, honouring
    // "Range: bytes=a-b" unless told not to. Fail answers 503 and Drop cuts the connection halfway for parts starting there.
    internal sealed class RangeServer : IDisposable
    {
        internal const string Archive = "/download/file.zip", Node = "/node/file.zip";
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new();
        readonly byte[] data;
        internal bool HonourRange = true;
        internal TimeSpan ChunkDelay = TimeSpan.Zero;
        internal readonly ConcurrentDictionary<long, int> Fail = new(), Drop = new(), Corrupt = new();
        // Every part (not the one-byte probe) is answered 503; with FailPartsAfter, every part after the first that many.
        internal bool FailParts;
        internal int FailPartsAfter = int.MaxValue;
        int partsAsked;
        // The JSON answered for /metadata/<item>; null answers 503.
        internal string? Metadata;
        // The ETag the file's answers carry; null sends none. Hang: a request for the file is never answered (logged with status 0).
        internal string? ETag;
        internal bool Hang;
        // Counts the parts being sent at once over every server that shares it.
        internal Concurrency? Together;
        internal sealed class Concurrency { internal int Active, Most; }
        internal readonly ConcurrentQueue<(string Path, long From, long To, int Status)> Requests = new();
        long served;
        int active, most;
        internal long Served => Interlocked.Read(ref served);
        internal int MostAtOnce => most;
        // The client ports of the connections whose answers have ended, and who waits for which of them.
        readonly object gate = new();
        readonly HashSet<int> ended = [];
        readonly List<(HashSet<int> Ports, TaskCompletionSource Done)> waiting = [];

        // Completes when the server has ended its answer on every connection from these client ports.
        internal Task Ended(IEnumerable<int> ports)
        {
            lock (gate)
            {
                var left = ports.Where(port => !ended.Contains(port)).ToHashSet();
                if (left.Count == 0) return Task.CompletedTask;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((left, done));
                return done.Task;
            }
        }

        void End(int port)
        {
            lock (gate)
            {
                ended.Add(port);
                foreach (var wait in waiting.ToList())
                    if (wait.Ports.Remove(port) && wait.Ports.Count == 0) { wait.Done.TrySetResult(); waiting.Remove(wait); }
            }
        }
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal Uri Url => new($"http://127.0.0.1:{Port}{Archive}");

        internal RangeServer(byte[] data)
        {
            this.data = data;
            listener.Start();
            _ = Accept();
        }

        public void Dispose() { stop.Cancel(); listener.Stop(); }

        async Task Accept()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch { return; }
                _ = Serve(client);
            }
        }

        async Task Serve(TcpClient client)
        {
            using var _ = client;
            int port = ((IPEndPoint)client.Client.RemoteEndPoint!).Port;
            try
            {
                var stream = client.GetStream();
                var head = new List<byte>();
                var one = new byte[1];
                while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
                {
                    if (await stream.ReadAsync(one) == 0) return;
                    head.Add(one[0]);
                }
                var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                string path = lines[0].Split(' ')[1];
                string? range = lines.Skip(1).FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))?.Split('=')[1];
                async Task Head(string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text + "Connection: close\r\n\r\n"));
                if (path == Archive)
                {
                    Requests.Enqueue((path, -1, -1, 302));
                    await Head($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{Port}{Node}\r\nContent-Length: 0\r\n");
                    return;
                }
                if (path.StartsWith("/metadata/"))
                {
                    Requests.Enqueue((path, -1, -1, Metadata == null ? 503 : 200));
                    if (Metadata == null) { await Head("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n"); return; }
                    var json = Encoding.UTF8.GetBytes(Metadata);
                    await Head($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n");
                    await stream.WriteAsync(json);
                    return;
                }
                long from = 0, to = data.Length - 1;
                bool partial = range != null && HonourRange;
                if (partial) { var ends = range!.Split('-'); from = long.Parse(ends[0]); to = long.Parse(ends[1]); }
                if (Hang)
                {
                    Requests.Enqueue((path, from, to, 0));
                    await Task.Delay(Timeout.Infinite, stop.Token);
                }
                int fails = 0;
                bool failPart = partial && to > from && (FailParts || Interlocked.Increment(ref partsAsked) > FailPartsAfter);
                if (failPart || Fail.TryGetValue(from, out fails) && fails > 0)
                {
                    if (!failPart) Fail[from] = fails - 1;
                    Requests.Enqueue((path, from, to, 503));
                    await Head("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n");
                    return;
                }
                Requests.Enqueue((path, from, to, partial ? 206 : 200));
                string etag = ETag == null ? "" : $"ETag: {ETag}\r\n";
                await Head(partial ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{to}/{data.Length}\r\nContent-Length: {to - from + 1}\r\n{etag}"
                    : $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\n{etag}");
                bool drop = Drop.TryGetValue(from, out int drops) && drops > 0;
                if (drop) Drop[from] = drops - 1;
                int corrupts = 0;
                bool corrupt = partial && to > from && Corrupt.TryGetValue(from, out corrupts) && corrupts > 0;
                if (corrupt) Corrupt[from] = corrupts - 1;
                int now = Interlocked.Increment(ref active);
                for (int seen = most; now > seen; seen = most) Interlocked.CompareExchange(ref most, now, seen);
                var together = partial && to > from ? Together : null;
                if (together != null)
                {
                    int both = Interlocked.Increment(ref together.Active);
                    for (int seen = together.Most; both > seen; seen = together.Most) Interlocked.CompareExchange(ref together.Most, both, seen);
                }
                try
                {
                    for (long at = from; at <= to; at += 65536)
                    {
                        if (drop && at - from >= (to - from) / 2) { client.Client.LingerState = new LingerOption(true, 0); return; }
                        int count = (int)Math.Min(65536, to - at + 1);
                        var block = data.AsMemory((int)at, count);
                        if (corrupt && at == from) { var damaged = block.ToArray(); damaged[100] ^= 0xA5; block = damaged; }
                        await stream.WriteAsync(block, stop.Token);
                        Interlocked.Add(ref served, count);
                        if (ChunkDelay > TimeSpan.Zero && at + count <= to) await Task.Delay(ChunkDelay, stop.Token);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                    if (together != null) Interlocked.Decrement(ref together.Active);
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally { End(port); }
        }
    }

    // The client side of a download's connections: every connection the HttpClient opens, and whether it is still open.
    sealed class ClientConnections
    {
        readonly ConcurrentDictionary<int, Tracked> opened = new();

        // The open connections a request was sent on.
        internal IReadOnlyList<int> Asked => opened.Where(c => c.Value.Asked && !c.Value.Closed).Select(c => c.Key).ToList();
        internal IEnumerable<int> Ports => opened.Keys;

        // The handler closes a stopped response's connection as it is disposed: by default it reads up to 1 MB of the rest
        // of the answer in the background first, and that drain would hold the connection open past the stop.
        internal HttpClient Client() => new(new SocketsHttpHandler
        {
            MaxResponseDrainSize = 0,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(context.DnsEndPoint, token); }
                catch { socket.Dispose(); throw; }
                var stream = new Tracked(socket);
                opened[((IPEndPoint)socket.LocalEndPoint!).Port] = stream;
                return stream;
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };

        sealed class Tracked(Socket socket) : NetworkStream(socket, ownsSocket: true)
        {
            int closed, asked;
            internal bool Closed => Volatile.Read(ref closed) != 0;
            internal bool Asked => Volatile.Read(ref asked) != 0;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            {
                Volatile.Write(ref asked, 1);
                return base.WriteAsync(buffer, token);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Volatile.Write(ref asked, 1);
                base.Write(buffer);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Volatile.Write(ref closed, 1);
                base.Dispose(disposing);
            }
        }
    }
}
