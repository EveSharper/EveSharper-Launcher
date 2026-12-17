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
// is reused after its end is checked, and progress reports bytes, speed and time left at least every second.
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
    }

    static string Folder(string root, string name) => Directory.CreateDirectory(Path.Combine(root, "download-" + name)).FullName;

    static ArchiveDownload Downloader(int connections = 4) => new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
    {
        Connections = connections, PartBytes = Part, ReportEvery = TimeSpan.FromMilliseconds(50),
        Stall = TimeSpan.FromSeconds(10), Backoff = _ => TimeSpan.FromMilliseconds(10)
    };

    static Task Fetch(ArchiveDownload download, RangeServer server, string target, CancellationToken token = default,
        Action<DownloadProgress>? progress = null, List<string>? status = null) =>
        download.Fetch(server.Url, target, Data.Length, Sha, progress ?? (_ => { }), message => { if (status != null) lock (status) status.Add(message); }, token);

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
        using var cancel = new CancellationTokenSource();
        try
        {
            await Fetch(Downloader(), server, target, cancel.Token, done => { if (done.Done >= Data.Length * 4L / 10) cancel.Cancel(); });
            throw new Exception("The download was not stopped.");
        }
        catch (OperationCanceledException) { }
        server.ChunkDelay = TimeSpan.Zero;
        // The server's answers to the stopped connections end before the next run's bytes are counted.
        for (var waited = Stopwatch.StartNew(); server.Active > 0; await Task.Delay(10))
            if (waited.Elapsed > TimeSpan.FromSeconds(10)) throw new Exception("The server still sends to a stopped download.");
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
        if (!shown.Any(l => l.Line.Contains($" of {Data.Length / 1e6:F1} MB · ") && l.Line.Contains(" MB/s · ") && l.Line.EndsWith(" s left")))
            throw new Exception("No progress line named the bytes done of the total, the speed and the time left: " + shown[^1].Line);
        if (!shown[^1].Line.Contains($"{Data.Length / 1e6:F1} of {Data.Length / 1e6:F1} MB") || shown[^1].Line.EndsWith(" left")) throw new Exception("The last progress line was not the whole file: " + shown[^1].Line);
    }

    sealed class Lines(Action<string> add) : IProgress<string>
    {
        public void Report(string value) => add(value);
    }

    // A minimal HTTP/1.1 server: /download/file.zip redirects to /node/file.zip, which serves the bytes, honouring
    // "Range: bytes=a-b" unless told not to. Fail answers 503 and Drop cuts the connection halfway for parts starting there.
    sealed class RangeServer : IDisposable
    {
        internal const string Archive = "/download/file.zip", Node = "/node/file.zip";
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new();
        readonly byte[] data;
        internal bool HonourRange = true;
        internal TimeSpan ChunkDelay = TimeSpan.Zero;
        internal readonly ConcurrentDictionary<long, int> Fail = new(), Drop = new();
        internal readonly ConcurrentQueue<(string Path, long From, long To, int Status)> Requests = new();
        long served;
        int open, active, most;
        internal long Served => Interlocked.Read(ref served);
        internal int MostAtOnce => most;
        // Connections the server has accepted and not yet closed.
        internal int Active => Volatile.Read(ref open);
        internal Uri Url => new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{Archive}");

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
                Interlocked.Increment(ref open);
                _ = Serve(client);
            }
        }

        async Task Serve(TcpClient client)
        {
            using var _ = client;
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
                    await Head($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{Node}\r\nContent-Length: 0\r\n");
                    return;
                }
                long from = 0, to = data.Length - 1;
                bool partial = range != null && HonourRange;
                if (partial) { var ends = range!.Split('-'); from = long.Parse(ends[0]); to = long.Parse(ends[1]); }
                if (Fail.TryGetValue(from, out int fails) && fails > 0)
                {
                    Fail[from] = fails - 1;
                    Requests.Enqueue((path, from, to, 503));
                    await Head("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n");
                    return;
                }
                Requests.Enqueue((path, from, to, partial ? 206 : 200));
                await Head(partial ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{to}/{data.Length}\r\nContent-Length: {to - from + 1}\r\n"
                    : $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\n");
                bool drop = Drop.TryGetValue(from, out int drops) && drops > 0;
                if (drop) Drop[from] = drops - 1;
                int now = Interlocked.Increment(ref active);
                for (int seen = most; now > seen; seen = most) Interlocked.CompareExchange(ref most, now, seen);
                try
                {
                    for (long at = from; at <= to; at += 65536)
                    {
                        if (drop && at - from >= (to - from) / 2) { client.Client.LingerState = new LingerOption(true, 0); return; }
                        int count = (int)Math.Min(65536, to - at + 1);
                        await stream.WriteAsync(data.AsMemory((int)at, count), stop.Token);
                        Interlocked.Add(ref served, count);
                        if (ChunkDelay > TimeSpan.Zero && at + count <= to) await Task.Delay(ChunkDelay, stop.Token);
                    }
                }
                finally { Interlocked.Decrement(ref active); }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally { Interlocked.Decrement(ref open); }
        }
    }
}
