using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class LocalPlaySession : IAsyncDisposable
{
    readonly AppContainer container;
    readonly LocalProxy proxy;
    readonly Process relay;
    readonly string client;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly Dictionary<int, Process> games = new();
    readonly TaskCompletionSource empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool stopping;
    internal Task Completion { get; }

    LocalPlaySession(AppContainer container, LocalProxy proxy, Process relay, string client, Process game, Process? server)
    {
        this.container = container;
        this.proxy = proxy;
        this.relay = relay;
        this.client = client;
        games.Add(1, game);
        _ = ObserveExit(1, game);
        Completion = Monitor(server);
    }

    async Task ObserveExit(int slot, Process game)
    {
        await game.WaitForExitAsync().ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            games.Remove(slot);
            game.Dispose();
            if (games.Count == 0) empty.TrySetResult();
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> LaunchAnother(IReadOnlyList<string> arguments, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (stopping || empty.Task.IsCompleted || relay.HasExited) return false;
            int slot = 1;
            while (games.ContainsKey(slot)) slot++;
            string profile = slot == 1 ? "EveSharper" : $"EveSharper-{slot}";
            await Task.Run(() => PrepareWritableFolder(client, "settings_" + profile, container), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var game = OpenGame(client, container, profile, arguments);
            games.Add(slot, game);
            _ = ObserveExit(slot, game);
            return true;
        }
        finally { gate.Release(); }
    }

    async Task Monitor(Process? server)
    {
        using var cancel = new CancellationTokenSource();
        try
        {
            await Task.WhenAny(empty.Task, shutdown.Task, relay.WaitForExitAsync(cancel.Token),
                server?.WaitForExitAsync(cancel.Token) ?? Task.Delay(Timeout.Infinite, cancel.Token)).ConfigureAwait(false);
        }
        finally
        {
            cancel.Cancel();
            await gate.WaitAsync().ConfigureAwait(false);
            try { stopping = true; container.Dispose(); }
            finally { gate.Release(); }
            await empty.Task.ConfigureAwait(false);
            await relay.WaitForExitAsync().ConfigureAwait(false);
            relay.Dispose();
            await proxy.DisposeAsync().ConfigureAwait(false);
        }
    }

    static string InstallRelay(string world)
    {
        // Keep the launcher installation read-only. Only the small relay and its
        // runtime descriptors need to be made readable by this world's game.
        var files = new Dictionary<string,byte[]>();
        using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string name = "EveSharper.LocalRelay" + suffix;
            using var stream = typeof(LocalPlaySession).Assembly.GetManifestResourceStream("Relay." + name)
                ?? throw new InvalidDataException("This launcher is missing the local connection helper.");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            files[name] = memory.ToArray();
            version.AppendData(SHA256.HashData(files[name]));
        }
        string folder = Path.Combine(world, "relay", Convert.ToHexString(version.GetHashAndReset()));
        PlayerAssets.CheckClientPath(world, folder);
        Directory.CreateDirectory(folder);
        foreach (var (name, bytes) in files)
        {
            string file = Path.Combine(folder, name);
            PlayerAssets.CheckClientPath(world, file);
            if (File.Exists(file))
            {
                if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) throw new IOException("The installed local connection helper has changed.");
                continue;
            }
            string stage = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
                File.Move(stage, file);
            }
            finally { File.Delete(stage); }
        }
        return folder;
    }

    internal static async Task<LocalPlaySession> Start(string world, string dotnet, Process? server,
        IProgress<string> progress, IReadOnlyList<string> extraArguments, CancellationToken token, WorldEndpoint? remote = null)
    {
        string client = PlayerAssets.ClientIn(world);
        string tq = Path.Combine(client, "tq");
        string relayDir = InstallRelay(world);
        string relayDll = Path.Combine(relayDir, "EveSharper.LocalRelay.dll");
        var container = new AppContainer(world);
        LocalProxy? proxy = null;
        Process? relay = null, game = null;
        try
        {
            progress.Report("Preparing Windows isolation for this EVE client…");
            await Task.Run(() =>
            {
                bool loose = Path.GetFullPath(client).Equals(Path.GetFullPath(world), StringComparison.OrdinalIgnoreCase);
                string[] gameFolders = loose ? [tq, Path.Combine(client, "ResFiles")] : [client];
                foreach (string dir in new[] { relayDir, Path.GetDirectoryName(dotnet)! }.Concat(gameFolders))
                {
                    token.ThrowIfCancellationRequested();
                    LocalProxy.GrantDirectory(dir, container.Identity, FileSystemRights.ReadAndExecute, true);
                }
                if (loose)
                {
                    LocalProxy.GrantDirectory(client, container.Identity, FileSystemRights.Traverse, false);
                    string index = Path.Combine(client, "index_tranquility.txt");
                    PlayerAssets.CheckClientPath(client, index);
                    LocalProxy.RunAcl(index, "/grant", "*" + container.Identity.Value + ":(R)");
                }
                foreach (string name in new[] { "cache", "settings_EveSharper" })
                {
                    PrepareWritableFolder(client, name, container);
                }
            }, token);
            token.ThrowIfCancellationRequested();
            proxy = new LocalProxy(container.Identity, server, remote);
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            string probePort = ((IPEndPoint)probe.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            relay = container.Start(dotnet, [relayDll, proxy.Endpoint, probePort], relayDir,
                new() { ["DOTNET_EnableDiagnostics"] = "0", ["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet)! });
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(30));
            var exited = relay.WaitForExitAsync(startup.Token);
            if (await Task.WhenAny(proxy.Ready, exited) == exited)
            {
                token.ThrowIfCancellationRequested();
                if (!relay.HasExited) throw new TimeoutException("Windows did not confirm the isolated local connection.");
                throw new IOException($"The isolated local connection could not start (exit {relay.ExitCode}).");
            }
            await proxy.Ready;
            startup.Cancel();
            token.ThrowIfCancellationRequested();
            if (server?.HasExited == true || relay.HasExited) throw new IOException("The local connection closed before EVE started.");
            progress.Report("Windows isolation verified. Opening EVE…");
            game = OpenGame(client, container, "EveSharper", extraArguments);
            return new LocalPlaySession(container, proxy, relay, client, game, server);
        }
        catch
        {
            container.Dispose();
            if (proxy != null) await proxy.DisposeAsync();
            relay?.Dispose();
            game?.Dispose();
            throw;
        }
    }

    static void PrepareWritableFolder(string client, string name, AppContainer container)
    {
        string dir = Path.Combine(client, "tq", name);
        PlayerAssets.CheckClientPath(client, dir);
        Directory.CreateDirectory(dir);
        LocalProxy.GrantDirectory(dir, container.Identity, FileSystemRights.Modify, true);
        LocalProxy.RunAcl(dir, "/setintegritylevel", "(OI)(CI)L");
    }

    static Process OpenGame(string client, AppContainer container, string profile, IReadOnlyList<string> arguments)
    {
        var env = new Dictionary<string,string> {
            ["EO_REMOTEFILECACHEFOLDER"] = Path.Combine(client, "ResFiles"),
            ["EVE_PUBLIC_GATEWAY_ADDRESS"] = "127.0.0.1:26003", ["EVE_CLIENT_SENTRY_DSN"] = LocalClientSettings.CrashSink,
            ["NO_PROXY"] = "127.0.0.1,localhost,::1", ["NO_GRPC_PROXY"] = "127.0.0.1,localhost,::1"
        };
        foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) env[key] = "http://127.0.0.1:26002/";
        string bin = Path.Combine(client, "tq", "bin64");
        return container.Start(Path.Combine(bin, "exefile.exe"),
            ["/settingsprofile=" + profile, "/triPlatform=dx11", "/noconsole", "/LUA:OFF", .. arguments], bin, env);
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!stopping)
            {
                stopping = true;
                foreach (var game in games.Values)
                    try { game.CloseMainWindow(); } catch (InvalidOperationException) { }
            }
        }
        finally { gate.Release(); }
        if (await Task.WhenAny(empty.Task, Task.Delay(1500)).ConfigureAwait(false) != empty.Task)
            shutdown.TrySetResult();
        await Completion.ConfigureAwait(false);
    }
}
