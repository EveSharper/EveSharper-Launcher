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
    readonly Process game;
    readonly Task lifetime;
    internal Task Completion => lifetime;
    internal bool Playing => !lifetime.IsCompleted && !game.HasExited && !relay.HasExited;

    LocalPlaySession(AppContainer container, LocalProxy proxy, Process relay, Process game, Process? server)
    {
        this.container = container;
        this.proxy = proxy;
        this.relay = relay;
        this.game = game;
        lifetime = Monitor(server);
    }

    async Task Monitor(Process? server)
    {
        using var cancel = new CancellationTokenSource();
        try
        {
            await Task.WhenAny(game.WaitForExitAsync(cancel.Token), relay.WaitForExitAsync(cancel.Token),
                server?.WaitForExitAsync(cancel.Token) ?? Task.Delay(Timeout.Infinite, cancel.Token)).ConfigureAwait(false);
        }
        finally
        {
            cancel.Cancel();
            container.Dispose();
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
                    string dir = Path.Combine(tq, name);
                    PlayerAssets.CheckClientPath(client, dir);
                    Directory.CreateDirectory(dir);
                    LocalProxy.GrantDirectory(dir, container.Identity, FileSystemRights.Modify, true);
                    LocalProxy.RunAcl(dir, "/setintegritylevel", "(OI)(CI)L");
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
            var env = new Dictionary<string,string> {
                ["EO_REMOTEFILECACHEFOLDER"] = Path.Combine(client, "ResFiles"),
                ["EVE_PUBLIC_GATEWAY_ADDRESS"] = "127.0.0.1:26003", ["EVE_CLIENT_SENTRY_DSN"] = LocalClientSettings.CrashSink,
                ["NO_PROXY"] = "127.0.0.1,localhost,::1", ["NO_GRPC_PROXY"] = "127.0.0.1,localhost,::1"
            };
            foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) env[key] = "http://127.0.0.1:26002/";
            string bin = Path.Combine(tq, "bin64");
            game = container.Start(Path.Combine(bin, "exefile.exe"),
                ["/settingsprofile=EveSharper", "/triPlatform=dx11", "/noconsole", "/LUA:OFF", .. extraArguments], bin, env);
            return new LocalPlaySession(container, proxy, relay, game, server);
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

    public async ValueTask DisposeAsync()
    {
        if (!lifetime.IsCompleted && !game.HasExited)
        {
            game.CloseMainWindow();
            if (await Task.WhenAny(lifetime, Task.Delay(1500)) != lifetime && !game.HasExited) game.Kill();
        }
        await lifetime;
        game.Dispose();
        relay.Dispose();
    }
}
