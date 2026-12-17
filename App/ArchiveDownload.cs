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
        string speed = BytesPerSecond > 0 ? $"{BytesPerSecond / 1e6:F1} MB/s" : "starting";
        string left = Left is { } time && Done < Total ? " · " + TimeLeft(time) : "";
        return $"Downloading {name} · {Size(Done, Total)} · {speed}{left}";
    }

    internal static string Size(long done, long total) => total >= 1_000_000_000
        ? $"{done / 1e9:F2} of {total / 1e9:F2} GB" : $"{done / 1e6:F1} of {total / 1e6:F1} MB";

    static string TimeLeft(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours} h {time.Minutes} min left"
        : time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min left" : $"{Math.Max(1, (int)time.TotalSeconds)} s left";
}

// Downloads one pinned archive with several ranged connections into "<target>.partial", recording each finished part's
// SHA-256 in "<target>.partial.json" so a cancelled, crashed or rebooted download resumes with the parts it lacks.
// The finished file must match the archive's pinned SHA-256; a mismatch is traced to the parts that changed on disk.
internal sealed class ArchiveDownload(HttpClient http)
{
    internal HttpClient Http { get; } = http;
    internal int Connections { get; init; } = 8;
    // The size of one part; by default the archive is cut into parts of up to 32 MB, at least four per connection.
    internal int? PartBytes { get; init; }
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

    public async Task Fetch(Uri url, string target, long bytes, string sha256, Action<DownloadProgress> progress,
        Action<string> status, CancellationToken token)
    {
        string partial = PartialPath(target), statePath = StatePath(target);
        int partBytes = PartBytes ?? (int)Math.Clamp(bytes / (Connections * 4L), 1L << 20, 32L << 20);
        var state = Resume(partial, statePath, bytes, sha256) ?? Reuse(target, partial, bytes, sha256, partBytes);
        state ??= new State(sha256, bytes, partBytes, new string?[(int)((bytes + partBytes - 1) / partBytes)], true);
        var job = new Job(this, url, partial, statePath, state, Path.GetFileName(target), progress, status);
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

    // The state of this launcher's own interrupted download of the archive, or null when there is none to resume.
    static State? Resume(string partial, string statePath, long bytes, string sha256)
    {
        if (!File.Exists(partial)) { File.Delete(statePath); return null; }
        State? state = null;
        try { state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(statePath)); }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        long length = new FileInfo(partial).Length;
        if (state == null || state.Bytes != bytes || state.Sha256 != sha256 || state.PartBytes <= 0 ||
            state.Blocks.Length != (bytes + state.PartBytes - 1) / state.PartBytes || length > bytes)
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

    sealed class Job : IDisposable
    {
        readonly ArchiveDownload owner;
        readonly Uri url;
        Uri source;
        readonly string statePath;
        State state;
        readonly SafeFileHandle file;
        readonly Action<DownloadProgress> progress;
        readonly Action<string> status;
        readonly object stateLock = new();
        long done;
        internal string Name { get; }
        internal long Done => Interlocked.Read(ref done);
        internal long Reused => Enumerable.Range(0, state.Blocks.Length).Where(part => state.Blocks[part] == "").Sum(part => (long)Length(part));
        long Bytes => state.Bytes;

        internal Job(ArchiveDownload owner, Uri url, string partial, string statePath, State state, string name,
            Action<DownloadProgress> progress, Action<string> status)
        {
            (this.owner, this.url, source, this.statePath, this.state, Name, this.progress, this.status) =
                (owner, url, url, statePath, state, name, progress, status);
            file = File.OpenHandle(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            for (int i = 0; i < state.Blocks.Length; i++) if (state.Blocks[i] != null) done += Length(i);
        }

        public void Dispose() => file.Dispose();

        long Start(int part) => (long)part * state.PartBytes;
        int Length(int part) => (int)Math.Min(state.PartBytes, Bytes - Start(part));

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
                var probe = await Probe(token);
                if (probe != null)
                {
                    await SingleStream(probe, token);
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

        // Asks for the first byte. Returns null when the server honours Range, or its whole-file answer when it ignores it.
        async Task<HttpResponseMessage?> Probe(CancellationToken token)
        {
            for (int failures = 0; ; failures++)
            {
                HttpResponseMessage? response = null;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    response = await owner.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    Accept(response);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (response.Content.Headers.ContentLength is { } length && length != Bytes)
                            throw new InvalidDataException($"The server's {Name} has {length} bytes; the pinned file has {Bytes}.");
                        return response;
                    }
                    if (response.Content.Headers.ContentRange is not { Unit: "bytes", Length: var total } || total != Bytes)
                        throw new InvalidDataException($"The server's {Name} has {response.Content.Headers.ContentRange?.Length} bytes; the pinned file has {Bytes}.");
                    // Later parts go straight to the server the archive redirected to.
                    source = response.RequestMessage?.RequestUri ?? url;
                    response.Dispose();
                    return null;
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
        async Task SingleStream(HttpResponseMessage first, CancellationToken token)
        {
            var response = first;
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
                        Record(part, await Receive(input, part, compare: false, attempt.Token, attempt));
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
                bool same = await Part(part, compare: true, token);
                if (same) break;
            }
            lock (stateLock) { state = state with { Checked = true }; Save(); }
        }

        async Task Parallel(CancellationToken token)
        {
            var missing = new Queue<int>(Enumerable.Range(0, state.Blocks.Length).Where(part => state.Blocks[part] == null));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            var workers = Enumerable.Range(0, Math.Min(owner.Connections, missing.Count)).Select(async _ =>
            {
                try
                {
                    while (true)
                    {
                        int part;
                        lock (missing) if (!missing.TryDequeue(out part)) return;
                        await Part(part, compare: false, linked.Token);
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

        // Downloads one part with retries and records it. With compare, returns whether the bytes on disk were the same.
        async Task<bool> Part(int part, bool compare, CancellationToken token)
        {
            long start = Start(part);
            int length = Length(part);
            for (int failures = 0; ; failures++)
            {
                long before = Done;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    attempt.CancelAfter(owner.Stall);
                    using var request = new HttpRequestMessage(HttpMethod.Get, source);
                    request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                    using var response = await owner.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                    Accept(response);
                    if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { } range ||
                        range.From != start || range.To != start + length - 1 || range.Length != Bytes)
                        throw new HttpRequestException($"The server did not send part {part + 1} of {Name} as asked.");
                    using var input = await response.Content.ReadAsStreamAsync(attempt.Token);
                    var same = new StrongBox<bool>(true);
                    string hash = await Receive(input, part, compare, attempt.Token, attempt, same);
                    Record(part, hash);
                    return same.Value;
                }
                catch (Exception ex) when (Retryable(ex, token))
                {
                    if (source != url) source = url;
                    await Retry(failures, ex, $"download part {part + 1} of", token);
                }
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
            status($"Could not {what} {Name} ({ex.Message}); trying again in {wait.TotalSeconds:F0} s.");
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

        // Hashes the whole file and each part in one pass. Null when it matches the pinned SHA-256; otherwise marks
        // the parts to download again and returns why.
        internal async Task<string?> Verify(CancellationToken token)
        {
            using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[4 << 20];
            var changed = new List<int>();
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
                    read += count; offset += count;
                    if (clock.Elapsed.TotalSeconds >= reported + owner.ReportEvery.TotalSeconds)
                    {
                        reported = clock.Elapsed.TotalSeconds;
                        status($"Checking {Name} · {DownloadProgress.Size(offset, Bytes)}");
                    }
                }
                if (state.Blocks[part] is { Length: > 0 } received && received != Convert.ToHexString(piece.GetHashAndReset())) changed.Add(part);
            }
            if (Convert.ToHexString(whole.GetHashAndReset()) == state.Sha256) return null;
            string cause;
            List<int> again;
            if (changed.Count > 0)
            {
                again = changed;
                cause = $"{Name} does not match its pinned checksum because {changed.Count} of its parts changed on disk after they were downloaded; downloading {(changed.Count == 1 ? "that part" : "those parts")} again.";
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
                foreach (int part in again) { state.Blocks[part] = null; Interlocked.Add(ref done, -Length(part)); }
                Save();
            }
            return cause;
        }
    }
}
