using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace EveSharper.Launcher;

// What a download has stored so far of its total, its current speed and the time left at that speed (null until it is known).
internal readonly record struct DownloadProgress(long Done, long Total, double BytesPerSecond, TimeSpan? Left)
{
    internal string Describe(string name)
    {
        string speed = BytesPerSecond > 0 ? Numbers.Text($"{BytesPerSecond / 1e6:F1} MB/s") : "starting";
        string left = Left is { } time && Done < Total ? " · " + TimeLeft(time) : "";
        return $"Downloading {name} · {Size(Done, Total)} · {speed}{left}";
    }

    internal static string Size(long done, long total) => total >= 1_000_000_000
        ? Numbers.Text($"{done / 1e9:F2} of {total / 1e9:F2} GB") : Numbers.Text($"{done / 1e6:F1} of {total / 1e6:F1} MB");

    static string TimeLeft(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours} h {time.Minutes} min left"
        : time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min left" : $"{Math.Max(1, (int)time.TotalSeconds)} s left";
}

// The pinned SHA-256 of each ChunkBytes-long piece of an archive (the last one shorter), computed once from a verified copy.
internal sealed record ChunkList(long ChunkBytes, IReadOnlyList<string> Sha256);

// Downloads one pinned archive with several ranged connections into "<target>.partial", recording each finished part's
// SHA-256 in "<target>.partial.json" so a cancelled, crashed or rebooted download resumes with the parts it lacks.
// The archive is defined by its hash, so it may come from any of several sources, tried in order: a source is probed only
// when it is needed, and one that fails a part Attempts times is left for the next. An archive.org source is downloaded
// from all the item's data nodes at once, as its metadata names them, each over its own connections; a connection takes
// the next part when it has finished one, so a faster node sends more parts, and a node that fails a part Attempts
// times is left for the others. ExtraNodes, data nodes the metadata does not name, join them only when their probe
// reports the size and ETag the named nodes report, and are left like any failing node, or at once when a chunk with
// a part from one does not match its checksum. With pinned Chunks each chunk is checked as soon as its parts are in,
// and a damaged chunk is downloaded again, from the next source.
// The finished file must match the archive's pinned SHA-256; a mismatch is traced to the parts that changed on disk.
internal sealed class ArchiveDownload(HttpClient http)
{
    internal HttpClient Http { get; } = http;
    // Connections per server: per data node for an archive.org source.
    internal int Connections { get; init; } = 8;
    // The size of one part; by default the archive is cut into parts of up to 32 MB, at least four per connection.
    // With Chunks a part is a whole fraction of a chunk.
    internal int? PartBytes { get; init; }
    // The archive's pinned per-chunk SHA-256 list; null or empty checks the whole file only.
    internal ChunkList? Chunks { get; init; }
    // More data nodes for an archive.org source than its metadata names, each used only when it is healthy and sends
    // the same file as the named nodes.
    internal IReadOnlyList<Uri> ExtraNodes { get; init; } = [];
    // How much longer than the named nodes an extra node's probe may take before the download starts without it.
    internal TimeSpan ExtraProbeWait { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan ReportEvery { get; init; } = TimeSpan.FromSeconds(1);
    // A connection that delivers nothing for this long is dropped and its part retried.
    internal TimeSpan Stall { get; init; } = TimeSpan.FromSeconds(60);
    internal int Attempts { get; init; } = 8;
    internal Func<int, TimeSpan> Backoff { get; init; } = failures => TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures, 6)));
    // How many reused parts from an earlier single-stream download are checked against the server, from its end backwards.
    const int ReusedChecks = 64;

    internal static string PartialPath(string target) => target + ".partial";
    internal static string StatePath(string target) => target + ".partial.json";

    // Launcher 0.3.0 and earlier wrote "<target>.<32 hex digits>.partial" with one stream from the start of the file.
    static IEnumerable<FileInfo> EarlierPartials(string target)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(target))!);
        if (!directory.Exists) return [];
        var pattern = new Regex("^" + Regex.Escape(Path.GetFileName(target)) + @"\.[0-9a-f]{32}\.partial$", RegexOptions.IgnoreCase);
        return directory.EnumerateFiles(Path.GetFileName(target) + ".*.partial").Where(file => pattern.IsMatch(file.Name));
    }

    // Bytes of this archive already on disk from an interrupted download, which the next download reuses.
    internal static long OnDisk(string target)
    {
        var partial = new FileInfo(PartialPath(target));
        return Math.Max(partial.Exists ? partial.Length : 0, EarlierPartials(target).Select(file => file.Length).DefaultIfEmpty(0).Max());
    }

    // Blocks: per part, null while it is missing, "" when it was reused from an earlier download and not yet checked,
    // else the SHA-256 of the bytes received for it. Checked: whether the end of a reused download was compared to the server.
    sealed record State(string Sha256, long Bytes, int PartBytes, string?[] Blocks, bool Checked);

    public async Task Fetch(IReadOnlyList<Uri> sources, string target, long bytes, string sha256, Action<DownloadProgress> progress,
        Action<string> status, CancellationToken token)
    {
        if (sources.Count == 0) throw new ArgumentException("Name at least one source.", nameof(sources));
        var chunks = Chunks is { Sha256.Count: > 0 } list ? list : null;
        if (chunks != null && (chunks.ChunkBytes <= 0 || chunks.Sha256.Count != (bytes + chunks.ChunkBytes - 1) / chunks.ChunkBytes))
            throw new ArgumentException($"The chunk list has {chunks.Sha256.Count} chunks of {chunks.ChunkBytes} bytes for a {bytes}-byte archive.");
        string partial = PartialPath(target), statePath = StatePath(target);
        int partBytes = PartSize(bytes, chunks);
        var state = Resume(partial, statePath, bytes, sha256, chunks) ?? Reuse(target, partial, bytes, sha256, partBytes);
        state ??= new State(sha256, bytes, partBytes, new string?[(int)((bytes + partBytes - 1) / partBytes)], true);
        var job = new Job(this, sources, chunks, partial, statePath, state, Path.GetFileName(target), progress, status);
        try
        {
            job.Save();
            if (!state.Checked && job.Reused > 0) status($"Reusing {DownloadProgress.Size(job.Reused, bytes)} from the earlier interrupted download.");
            for (int round = 0; ; round++)
            {
                await job.Download(token);
                string? cause = await job.Verify(token);
                if (cause == null) break;
                if (round == 2)
                {
                    job.Dispose();
                    File.Delete(partial); File.Delete(statePath);
                    throw new InvalidDataException($"Archive integrity check failed for {job.Name}: {cause}");
                }
                status(cause);
            }
        }
        finally { job.Dispose(); }
        File.Move(partial, target);
        File.Delete(statePath);
    }

    // Parts of up to 32 MB, at least four per connection and at least 1 MB, unless set; with chunks a part divides a chunk.
    int PartSize(long bytes, ChunkList? chunks)
    {
        int wanted = PartBytes ?? (int)Math.Clamp(bytes / (Connections * 4L), 1L << 20, 32L << 20);
        if (chunks == null) return wanted;
        if (PartBytes != null && chunks.ChunkBytes % wanted != 0)
            throw new ArgumentException($"A part of {wanted} bytes does not divide a chunk of {chunks.ChunkBytes} bytes.");
        long pieces = (chunks.ChunkBytes + wanted - 1) / wanted;
        while (chunks.ChunkBytes % pieces != 0) pieces++;
        return (int)(chunks.ChunkBytes / pieces);
    }

    // The state of this launcher's own interrupted download of the archive, or null when there is none to resume.
    static State? Resume(string partial, string statePath, long bytes, string sha256, ChunkList? chunks)
    {
        if (!File.Exists(partial)) { File.Delete(statePath); return null; }
        State? state = null;
        try { state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(statePath)); }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        long length = new FileInfo(partial).Length;
        if (state == null || state.Bytes != bytes || state.Sha256 != sha256 || state.PartBytes <= 0 ||
            state.Blocks.Length != (bytes + state.PartBytes - 1) / state.PartBytes || length > bytes ||
            chunks != null && chunks.ChunkBytes % state.PartBytes != 0)
        {
            File.Delete(partial); File.Delete(statePath);
            return null;
        }
        // A part recorded as received but beyond the end of the file never reached the disk.
        for (int i = 0; i < state.Blocks.Length; i++)
            if (state.Blocks[i] != null && Math.Min(bytes, (i + 1L) * state.PartBytes) > length) state.Blocks[i] = null;
        return state;
    }

    // Takes over the largest partial download an earlier launcher left behind (it was written from the start of the file)
    // and deletes the other ones no running launcher holds open.
    static State? Reuse(string target, string partial, long bytes, string sha256, int partBytes)
    {
        var found = new List<FileInfo>();
        foreach (var file in EarlierPartials(target))
        {
            try { using (File.Open(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } found.Add(file); }
            catch (IOException) { } // Still being written by a running earlier launcher.
            catch (UnauthorizedAccessException) { }
        }
        var best = found.Where(file => file.Length <= bytes).MaxBy(file => file.Length);
        foreach (var file in found.Where(file => file != best)) File.Delete(file.FullName);
        if (best == null) return null;
        File.Move(best.FullName, partial);
        var blocks = new string?[(int)((bytes + partBytes - 1) / partBytes)];
        for (int i = 0; i < blocks.Length && Math.Min(bytes, (i + 1L) * partBytes) <= best.Length; i++) blocks[i] = "";
        return new State(sha256, bytes, partBytes, blocks, false);
    }

    // An archive.org download URL (https://archive.org/download/<item>/<file>) names an item whose metadata lists the
    // data nodes that hold it, d1 and d2; the file is at https://<node><dir>/<file> on each. Null when the URL names no
    // item or its metadata cannot be read.
    async Task<IReadOnlyList<Uri>?> DataNodes(Uri url, CancellationToken token)
    {
        string[] path = url.AbsolutePath.Split('/');
        if (url.IsFile || path is not ["", "download", { Length: > 0 } item, _, ..] || path[^1].Length == 0) return null;
        string file = string.Join('/', path[3..]);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(Stall);
        try
        {
            using var response = await Http.GetAsync(new Uri(url, "/metadata/" + item), attempt.Token);
            if (!response.IsSuccessStatusCode) return null;
            using var metadata = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(attempt.Token), default, attempt.Token);
            var root = metadata.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("dir", out var dir) || dir.GetString() is not ['/', ..] folder) return null;
            var nodes = new List<Uri>();
            foreach (string name in new[] { "d1", "d2" })
                if (root.TryGetProperty(name, out var host) && host.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate($"{url.Scheme}://{host.GetString()}{folder}/{file}", UriKind.Absolute, out var node) &&
                    node.Authority.Equals(host.GetString(), StringComparison.OrdinalIgnoreCase) && !nodes.Contains(node))
                    nodes.Add(node);
            return nodes.Count > 0 ? nodes : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException) { return null; }
    }

    // One server a source's parts go to: a data node its metadata names, or the source's own URL. At: where its parts go,
    // the server its URL redirected to. Extra: a node from ExtraNodes, not named by the metadata. ETag: what its probe reported.
    sealed class Node(Uri url, bool extra = false)
    {
        internal Uri Url { get; } = url;
        internal bool Extra { get; } = extra;
        internal Uri At = url;
        internal string? ETag;
        internal bool Dead;
        internal string Host => Url.IsFile ? Url.LocalPath : Url.Authority;
    }

    // One place the archive can be downloaded from, through one or more nodes; a source with no node left is dead.
    sealed class Source(Uri url, int index)
    {
        internal Uri Url { get; } = url;
        internal int Index { get; } = index;
        internal List<Node> Nodes = [new(url)];
        internal bool Probed, Ranged, Dead;
        internal string Host => Url.IsFile ? Url.LocalPath : Url.Authority;
    }

    sealed class Job : IDisposable
    {
        readonly ArchiveDownload owner;
        readonly List<Source> sources;
        readonly ChunkList? chunks;
        readonly SemaphoreSlim picking = new(1, 1);
        // Why the last source was given up, thrown when none is left.
        ExceptionDispatchInfo? failure;
        // A source that ignores Range and its whole-file answer to the probe, read when no source honours Range.
        (Source Source, HttpResponseMessage? Answer)? whole;
        readonly string statePath;
        State state;
        readonly SafeFileHandle file;
        readonly Action<DownloadProgress> progress;
        readonly Action<string> status;
        readonly object stateLock = new();
        // Per part: the source to try first, and the source and node that sent the bytes on disk. Per chunk: checked since
        // its parts came in, and how often it came in damaged.
        readonly int[] preferred, servedBy;
        readonly Node?[] servedNode;
        readonly bool[] chunkChecked;
        readonly int[] chunkFailures;
        long done;
        internal string Name { get; }
        internal long Done => Interlocked.Read(ref done);
        internal long Reused => Enumerable.Range(0, state.Blocks.Length).Where(part => state.Blocks[part] == "").Sum(part => (long)Length(part));
        long Bytes => state.Bytes;

        internal Job(ArchiveDownload owner, IReadOnlyList<Uri> sources, ChunkList? chunks, string partial, string statePath, State state,
            string name, Action<DownloadProgress> progress, Action<string> status)
        {
            (this.owner, this.chunks, this.statePath, this.state, Name, this.progress, this.status) =
                (owner, chunks, statePath, state, name, progress, status);
            this.sources = sources.Select((url, index) => new Source(url, index)).ToList();
            preferred = new int[state.Blocks.Length];
            servedBy = new int[state.Blocks.Length];
            servedNode = new Node?[state.Blocks.Length];
            chunkChecked = new bool[chunks?.Sha256.Count ?? 0];
            chunkFailures = new int[chunkChecked.Length];
            file = File.OpenHandle(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            for (int i = 0; i < state.Blocks.Length; i++) if (state.Blocks[i] != null) done += Length(i);
        }

        public void Dispose() { file.Dispose(); whole?.Answer?.Dispose(); }

        long Start(int part) => (long)part * state.PartBytes;
        int Length(int part) => (int)Math.Min(state.PartBytes, Bytes - Start(part));
        int ChunkOf(int part) => (int)(Start(part) / chunks!.ChunkBytes);
        int PartsPerChunk => (int)(chunks!.ChunkBytes / state.PartBytes);
        IEnumerable<int> PartsOf(int chunk) =>
            Enumerable.Range(chunk * PartsPerChunk, Math.Min(PartsPerChunk, state.Blocks.Length - chunk * PartsPerChunk));

        internal void Save()
        {
            lock (stateLock) PlayerAssets.ReplaceClientFile(statePath, JsonSerializer.SerializeToUtf8Bytes(state));
        }

        void Record(int part, string? hash)
        {
            lock (stateLock) { state.Blocks[part] = hash; Save(); }
        }

        internal async Task Download(CancellationToken token)
        {
            if (state.Blocks.All(block => block != null) && state.Checked) return;
            using var stopReports = CancellationTokenSource.CreateLinkedTokenSource(token);
            var reports = Report(stopReports.Token);
            try
            {
                // Each round probes its sources again, so parts go to the server the archive redirects to now.
                foreach (var source in sources) source.Probed = false;
                whole?.Answer?.Dispose();
                whole = null;
                if (await Pick(0, token) == null)
                {
                    if (whole is not var (wholeSource, answer)) { failure!.Throw(); return; }
                    whole = null;
                    await SingleStream(wholeSource, answer, token);
                    return;
                }
                if (!state.Checked) await CheckReused(token);
                await Parallel(token);
            }
            finally
            {
                stopReports.Cancel();
                await reports;
            }
        }

        // The first usable source that honours Range, starting at index from and wrapping around; null when none does.
        // A source is probed when it is first needed in a round; one that cannot be reached or sends another file is left.
        async Task<Source?> Pick(int from, CancellationToken token)
        {
            await picking.WaitAsync(token);
            try
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    var source = sources[(from + i) % sources.Count];
                    if (source.Dead) continue;
                    if (!source.Probed)
                    {
                        try { await Probe(source, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested &&
                            ex is IOException or HttpRequestException or InvalidDataException or InvalidOperationException)
                        {
                            Drop(source, ex);
                            continue;
                        }
                    }
                    if (source.Ranged) return source;
                }
                return null;
            }
            finally { picking.Release(); }
        }

        // Gives a source up for this download; when another is left, the download goes on there.
        void Drop(Source source, Exception why)
        {
            lock (stateLock)
            {
                if (source.Dead) return;
                source.Dead = true;
                failure = ExceptionDispatchInfo.Capture(why);
            }
            if (sources.Any(other => !other.Dead)) status($"Stopped downloading {Name} from {source.Host}: {why.Message} Using the next source.");
        }

        // Gives one node of a source up for this download; the source's other nodes go on, and with none left the source is given up.
        void Drop(Source source, Node node, Exception why)
        {
            string left;
            lock (stateLock)
            {
                if (node.Dead || source.Dead) return;
                left = string.Join(" and ", source.Nodes.Where(other => other != node && !other.Dead).Select(other => other.Host));
                if (left.Length > 0) node.Dead = true;
            }
            if (left.Length == 0) Drop(source, why);
            else status($"Stopped downloading {Name} from {node.Host}: {why.Message} Going on from {left}.");
        }

        // The node a connection's parts from the source go to: the connections share out over the source's live nodes. Null
        // when the source is given up.
        Node? NodeFor(Source source, int connection)
        {
            lock (stateLock)
            {
                if (source.Dead) return null;
                var live = source.Nodes.Where(node => !node.Dead).ToList();
                return live[connection % live.Count];
            }
        }

        // How many nodes the download's connections share out over: those of the first source still in use.
        int LiveNodes()
        {
            lock (stateLock)
                return Math.Max(1, sources.FirstOrDefault(source => source is { Dead: false, Probed: true, Ranged: true })?.Nodes.Count(node => !node.Dead) ?? 1);
        }

        // An archive.org source is probed at each of the data nodes its metadata names and at the extra nodes, at once,
        // and goes on with the named nodes that honour Range; an extra node joins them only when the named nodes agree on
        // an ETag and it reports that ETag for the pinned size, by ExtraProbeWait after the named nodes have answered, so
        // an extra node that does not answer does not hold the start. When the metadata cannot be read or no named node
        // answers, the source's own URL is probed.
        async Task Probe(Source source, CancellationToken token)
        {
            if (await owner.DataNodes(source.Url, token) is { } urls)
            {
                var nodes = urls.Select(url => new Node(url))
                    .Concat(owner.ExtraNodes.Where(url => !urls.Contains(url)).Select(url => new Node(url, extra: true))).ToList();
                var probes = nodes.Select(node => ProbeNode(node, token)).ToList();
                await Task.WhenAll(probes.Where((_, i) => !nodes[i].Extra));
                await Task.WhenAny(Task.WhenAll(probes.Where((_, i) => nodes[i].Extra)), Task.Delay(owner.ExtraProbeWait, token));
                token.ThrowIfCancellationRequested();
                var answered = probes.Select(probe => probe.IsCompletedSuccessfully && probe.Result).ToList();
                var named = nodes.Where((node, i) => answered[i] && !node.Extra).ToList();
                if (named.Count > 0)
                {
                    if (named.Select(node => node.ETag).Distinct().ToList() is [{ } etag])
                        named.AddRange(nodes.Where((node, i) => answered[i] && node.Extra && node.ETag == etag));
                    lock (stateLock) source.Nodes = named;
                    (source.Probed, source.Ranged) = (true, true);
                    return;
                }
            }
            lock (stateLock) source.Nodes = [new(source.Url)];
            await ProbeUrl(source, token);
        }

        // Asks a data node once for the first byte: whether it sends the pinned file's bytes in ranges, within Stall, and
        // which ETag it gives them.
        async Task<bool> ProbeNode(Node node, CancellationToken token)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(owner.Stall);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, node.Url);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using var response = await owner.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { Unit: "bytes", Length: var total } || total != Bytes)
                    return false;
                node.At = response.RequestMessage?.RequestUri ?? node.Url;
                node.ETag = response.Headers.ETag?.ToString();
                return true;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException) { return false; }
        }

        // Asks the source's URL for the first byte. A source that honours Range sends its parts to the node it redirected to;
        // one that ignores it keeps its whole-file answer for a single stream when no source honours Range.
        async Task ProbeUrl(Source source, CancellationToken token)
        {
            for (int failures = 0; ; failures++)
            {
                HttpResponseMessage? response = null;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    response = await owner.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    Accept(response);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (response.Content.Headers.ContentLength is { } length && length != Bytes)
                            throw new InvalidDataException($"The server's {Name} has {length} bytes; the pinned file has {Bytes}.");
                        (source.Probed, source.Ranged) = (true, false);
                        if (whole == null) whole = (source, response);
                        else response.Dispose();
                        return;
                    }
                    if (response.Content.Headers.ContentRange is not { Unit: "bytes", Length: var total } || total != Bytes)
                        throw new InvalidDataException($"The server's {Name} has {response.Content.Headers.ContentRange?.Length} bytes; the pinned file has {Bytes}.");
                    // Later parts go straight to the server the archive redirected to.
                    source.Nodes[0].At = response.RequestMessage?.RequestUri ?? source.Url;
                    (source.Probed, source.Ranged) = (true, true);
                    response.Dispose();
                    return;
                }
                catch (Exception ex) when (Retryable(ex, token))
                {
                    response?.Dispose();
                    await Retry(failures, ex, "reach", token);
                }
                catch { response?.Dispose(); throw; }
            }
        }

        // The server ignores Range: the whole file streams through one connection from its start.
        async Task SingleStream(Source source, HttpResponseMessage? first, CancellationToken token)
        {
            var response = first;
            var url = source.Url;
            for (int failures = 0; ; failures++)
            {
                lock (stateLock) Array.Fill(state.Blocks, null);
                state = state with { Checked = true };
                Interlocked.Exchange(ref done, 0);
                try
                {
                    response ??= await owner.Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                    Accept(response);
                    if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException($"The server answered {(int)response.StatusCode} for {Name}.");
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(owner.Stall);
                    using var input = await response.Content.ReadAsStreamAsync(attempt.Token);
                    for (int part = 0; part < state.Blocks.Length; part++)
                    {
                        (servedBy[part], servedNode[part]) = (source.Index, null);
                        Record(part, await Receive(input, part, compare: false, attempt.Token, attempt));
                    }
                    if (await input.ReadAsync(new byte[1], attempt.Token) != 0) throw new InvalidDataException($"The server's {Name} is longer than the pinned file.");
                    return;
                }
                catch (Exception ex) when (Retryable(ex, token))
                {
                    await Retry(failures, ex, "download", token);
                }
                finally { response?.Dispose(); response = null; }
            }
        }

        // An earlier launcher's partial download is trusted only where the server's bytes match it: its last part is
        // downloaded again and compared, moving back part by part while they differ (a crash can leave zeros at its end).
        async Task CheckReused(CancellationToken token)
        {
            int part = Array.LastIndexOf(state.Blocks, "");
            for (int checks = 0; part >= 0 && state.Blocks[part] == ""; checks++, part--)
            {
                if (checks == ReusedChecks)
                {
                    for (int i = 0; i <= part; i++) if (state.Blocks[i] == "") { state.Blocks[i] = null; Interlocked.Add(ref done, -Length(i)); }
                    break;
                }
                Interlocked.Add(ref done, -Length(part));
                lock (stateLock) state.Blocks[part] = null;
                bool same = await Part(part, connection: 0, compare: true, token);
                if (same) break;
            }
            lock (stateLock) { state = state with { Checked = true }; Save(); }
        }

        // Downloads the missing parts over Connections connections per node, each taking the next part from one queue when
        // it has finished one, so each node sends parts as fast as it can. A node given up ends the connections beyond
        // Connections per node left. A chunk found damaged once its parts are in puts its parts back in the queue, so a
        // connection waits while parts are still out that may come back.
        async Task Parallel(CancellationToken token)
        {
            var missing = new Queue<int>(Enumerable.Range(0, state.Blocks.Length).Where(part => state.Blocks[part] == null));
            int outstanding = missing.Count;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            var workers = Enumerable.Range(0, Math.Min(owner.Connections * LiveNodes(), missing.Count)).Select(async connection =>
            {
                try
                {
                    while (true)
                    {
                        if (connection >= owner.Connections * LiveNodes()) return;
                        int part;
                        lock (missing)
                            if (!missing.TryDequeue(out part))
                            {
                                if (outstanding == 0) return;
                                part = -1;
                            }
                        if (part < 0) { await Task.Delay(20, linked.Token); continue; }
                        await Part(part, connection, compare: false, linked.Token);
                        var again = await CheckChunk(part, linked.Token);
                        lock (missing)
                        {
                            foreach (int back in again) missing.Enqueue(back);
                            outstanding += again.Count - 1;
                        }
                    }
                }
                catch { linked.Cancel(); throw; }
            }).ToList();
            try { await Task.WhenAll(workers); }
            catch (Exception first)
            {
                token.ThrowIfCancellationRequested();
                ExceptionDispatchInfo.Throw(workers.Select(worker => worker.Exception?.InnerException)
                    .FirstOrDefault(ex => ex is not null and not OperationCanceledException) ?? first);
            }
        }

        // Downloads one part over the connection's node with retries and records it. With compare, returns whether the bytes
        // on disk were the same. A node that fails the part Attempts times is given up and the part goes on at the source's
        // next node, or at the next source when it has none left.
        async Task<bool> Part(int part, int connection, bool compare, CancellationToken token)
        {
            long start = Start(part);
            int length = Length(part);
            var source = await Pick(preferred[part], token) ?? NoSourceLeft();
            Node? tried = null;
            for (int failures = 0; ; failures++)
            {
                Node? node;
                while ((node = NodeFor(source, connection)) == null) source = await Pick(source.Index + 1, token) ?? NoSourceLeft();
                if (node != tried) (tried, failures) = (node, 0);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    attempt.CancelAfter(owner.Stall);
                    using var request = new HttpRequestMessage(HttpMethod.Get, node.At);
                    request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                    using var response = await owner.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                    Accept(response);
                    if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { } range ||
                        range.From != start || range.To != start + length - 1 || range.Length != Bytes)
                        throw new HttpRequestException($"The server did not send part {part + 1} of {Name} as asked.");
                    using var input = await response.Content.ReadAsStreamAsync(attempt.Token);
                    var same = new StrongBox<bool>(true);
                    string hash = await Receive(input, part, compare, attempt.Token, attempt, same);
                    (servedBy[part], servedNode[part]) = (source.Index, node);
                    Record(part, hash);
                    return same.Value;
                }
                catch (Exception ex) when (Retryable(ex, token))
                {
                    node.At = node.Url;
                    if (failures + 1 >= owner.Attempts)
                        Drop(source, node, new IOException($"Could not download part {part + 1} of {Name} after {owner.Attempts} tries: {ex.Message}", ex));
                    else await Retry(failures, ex, $"download part {part + 1} of", token);
                }
            }
        }

        Source NoSourceLeft()
        {
            failure!.Throw();
            throw new UnreachableException();
        }

        // Once every part of the part's chunk is in, hashes the chunk from disk. A chunk that does not match its pinned
        // SHA-256 is marked missing and its parts returned to be downloaded again, from the source after the one that sent
        // them; a chunk damaged more often than there are sources is given up.
        async Task<IReadOnlyList<int>> CheckChunk(int part, CancellationToken token)
        {
            if (chunks == null) return [];
            int chunk = ChunkOf(part);
            var parts = PartsOf(chunk).ToList();
            lock (stateLock)
            {
                if (chunkChecked[chunk] || parts.Any(p => state.Blocks[p] == null)) return [];
                chunkChecked[chunk] = true;
            }
            long start = chunk * chunks.ChunkBytes;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[4 << 20];
            for (long at = start, end = Math.Min(Bytes, start + chunks.ChunkBytes); at < end;)
            {
                int count = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - at)), at, token);
                if (count == 0) throw new IOException($"{Name} ended before its chunk {chunk + 1}.");
                hash.AppendData(buffer, 0, count);
                at += count;
            }
            if (Convert.ToHexString(hash.GetHashAndReset()).Equals(chunks.Sha256[chunk], StringComparison.OrdinalIgnoreCase)) return [];
            // An extra node that sent a part of the damaged chunk is left at once, and the chunk comes again from the nodes
            // the metadata names, without counting against the chunk.
            var extra = parts.Select(p => (Source: sources[servedBy[p]], Node: servedNode[p])).Where(sent => sent.Node is { Extra: true }).Distinct().ToList();
            if (extra.Count > 0)
            {
                foreach (var (source, node) in extra)
                    Drop(source, node!, new InvalidDataException($"Chunk {chunk + 1} of {Name} with a part from it does not match its pinned checksum."));
                lock (stateLock) { Requeue(parts, nextSource: false); Save(); }
                return parts;
            }
            string from = sources[servedBy[part]].Host;
            lock (stateLock)
            {
                if (++chunkFailures[chunk] > sources.Count)
                    throw new InvalidDataException($"Chunk {chunk + 1} of {Name} came in damaged {chunkFailures[chunk]} times; no source sent it intact.");
                Requeue(parts);
                Save();
            }
            status($"Chunk {chunk + 1} of {Name} from {from} does not match its pinned checksum; downloading it again{(sources.Count > 1 ? " from the next source" : "")}.");
            return parts;
        }

        // Marks a damaged chunk's parts missing, to be downloaded again; with nextSource from the source after the one that
        // sent each. Callers hold stateLock.
        void Requeue(IEnumerable<int> parts, bool nextSource = true)
        {
            foreach (int part in parts)
            {
                if (state.Blocks[part] != null) Interlocked.Add(ref done, -Length(part));
                state.Blocks[part] = null;
                if (nextSource) preferred[part] = (servedBy[part] + 1) % sources.Count;
                chunkChecked[ChunkOf(part)] = false;
            }
        }

        sealed class StrongBox<T>(T value) { public T Value = value; }

        // Writes one part from the stream at its place in the file, counting progress, and returns the SHA-256 of what came.
        async Task<string> Receive(Stream input, int part, bool compare, CancellationToken token,
            CancellationTokenSource? stall = null, StrongBox<bool>? same = null)
        {
            long offset = Start(part), counted = 0;
            int length = Length(part);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            var disk = compare ? new byte[buffer.Length] : null;
            try
            {
                while (counted < length)
                {
                    int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - counted)), token);
                    if (count == 0) throw new IOException($"The server ended part {part + 1} of {Name} early.");
                    stall?.CancelAfter(owner.Stall);
                    if (disk != null && same!.Value)
                        same.Value = RandomAccess.Read(file, disk.AsSpan(0, count), offset + counted) == count &&
                            disk.AsSpan(0, count).SequenceEqual(buffer.AsSpan(0, count));
                    hash.AppendData(buffer, 0, count);
                    await RandomAccess.WriteAsync(file, buffer.AsMemory(0, count), offset + counted, token);
                    counted += count;
                    Interlocked.Add(ref done, count);
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            catch
            {
                Interlocked.Add(ref done, -counted);
                throw;
            }
        }

        void Accept(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode) return;
            var code = (int)response.StatusCode;
            var error = new HttpRequestException($"The server answered {code} {response.ReasonPhrase} for {Name}.", null, response.StatusCode);
            throw code is 408 or 429 || code >= 500 ? error : new InvalidOperationException(error.Message, error);
        }

        // Network failures, stalls, server errors and malformed answers are retried; the caller's cancel and refusals are not.
        static bool Retryable(Exception ex, CancellationToken token) => !token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException;

        async Task Retry(int failures, Exception ex, string what, CancellationToken token)
        {
            if (failures + 1 >= owner.Attempts)
                throw new IOException($"Could not {what} {Name} after {owner.Attempts} tries: {ex.Message}", ex);
            var wait = owner.Backoff(failures);
            status(Numbers.Text($"Could not {what} {Name} ({ex.Message}); trying again in {wait.TotalSeconds:F0} s."));
            await Task.Delay(wait, token);
        }

        // Reports every ReportEvery and once more at the end; the speed is that of the last 10 seconds.
        async Task Report(CancellationToken stop)
        {
            var clock = Stopwatch.StartNew();
            var samples = new Queue<(double Seconds, long Done)>();
            for (bool last = false; ; )
            {
                double now = clock.Elapsed.TotalSeconds;
                long current = Done;
                samples.Enqueue((now, current));
                while (samples.Count > 2 && now - samples.Peek().Seconds > 10) samples.Dequeue();
                var (since, then) = samples.Peek();
                double speed = now > since ? Math.Max(0, (current - then) / (now - since)) : 0;
                // The time left is shown once the speed rests on 3 seconds or more, so the first second's guess is not shown.
                progress(new DownloadProgress(current, Bytes, speed, speed > 0 && now - since >= 3 ? TimeSpan.FromSeconds((Bytes - current) / speed) : null));
                if (last) return;
                try { await Task.Delay(owner.ReportEvery, stop); }
                catch (OperationCanceledException) { last = true; }
            }
        }

        // Hashes the whole file, each part and each pinned chunk in one pass. Null when it matches the pinned SHA-256;
        // otherwise marks the parts to download again and returns why.
        internal async Task<string?> Verify(CancellationToken token)
        {
            using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var chunk = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[4 << 20];
            var changed = new List<int>();
            var damaged = new List<int>();
            var clock = Stopwatch.StartNew();
            long offset = 0;
            double reported = -1;
            for (int part = 0; part < state.Blocks.Length; part++)
            {
                using var piece = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long read = 0; read < Length(part);)
                {
                    int count = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(buffer.Length, Length(part) - read)), offset, token);
                    if (count == 0) throw new IOException($"{Name} ended before its part {part + 1}.");
                    whole.AppendData(buffer, 0, count);
                    piece.AppendData(buffer, 0, count);
                    if (chunks != null) chunk.AppendData(buffer, 0, count);
                    read += count; offset += count;
                    if (clock.Elapsed.TotalSeconds >= reported + owner.ReportEvery.TotalSeconds)
                    {
                        reported = clock.Elapsed.TotalSeconds;
                        status($"Checking {Name} · {DownloadProgress.Size(offset, Bytes)}");
                    }
                }
                if (state.Blocks[part] is { Length: > 0 } received && received != Convert.ToHexString(piece.GetHashAndReset())) changed.Add(part);
                if (chunks != null && (offset % chunks.ChunkBytes == 0 || offset == Bytes) &&
                    !Convert.ToHexString(chunk.GetHashAndReset()).Equals(chunks.Sha256[ChunkOf(part)], StringComparison.OrdinalIgnoreCase))
                    damaged.Add(ChunkOf(part));
            }
            if (Convert.ToHexString(whole.GetHashAndReset()) == state.Sha256) return null;
            string cause;
            List<int> again;
            if (changed.Count > 0)
            {
                again = changed;
                cause = $"{Name} does not match its pinned checksum because {changed.Count} of its parts changed on disk after they were downloaded; downloading {(changed.Count == 1 ? "that part" : "those parts")} again.";
            }
            else if (damaged.Count > 0)
            {
                again = damaged.SelectMany(PartsOf).ToList();
                cause = $"{Name} does not match its pinned checksum because {damaged.Count} of its chunks do not match theirs; downloading {(damaged.Count == 1 ? "that chunk" : "those chunks")} again.";
                lock (stateLock)
                {
                    foreach (int bad in damaged) chunkFailures[bad]++;
                    // The next round asks the source after the one that sent the damaged chunk.
                    foreach (int part in again) preferred[part] = (servedBy[part] + 1) % sources.Count;
                }
            }
            else if ((again = Enumerable.Range(0, state.Blocks.Length).Where(part => state.Blocks[part] == "").ToList()).Count > 0)
                cause = $"{Name} does not match its pinned checksum and the part reused from the earlier interrupted download cannot be checked piece by piece; downloading that part again.";
            else
            {
                again = Enumerable.Range(0, state.Blocks.Length).ToList();
                cause = $"{Name} does not match its pinned checksum although every part was stored as it was received, so the server sent different bytes; downloading the whole file again.";
            }
            lock (stateLock)
            {
                foreach (int part in again)
                {
                    state.Blocks[part] = null;
                    Interlocked.Add(ref done, -Length(part));
                    if (chunks != null) chunkChecked[ChunkOf(part)] = false;
                }
                Save();
            }
            return cause;
        }
    }
}
