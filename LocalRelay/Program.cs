using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using EveSharper.LocalPlay;

internal static class Program
{
    [DllImport("advapi32", SetLastError=true)]
    static extern bool GetTokenInformation(IntPtr token, int type, byte[] result, int length, out int used);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static async Task<bool> IsOffline(int probePort)
    {
        using var user = WindowsIdentity.GetCurrent();
        byte[] field = new byte[64];
        if (!GetTokenInformation(user.Token, 29, field, field.Length, out _) || BitConverter.ToInt32(field) != 1) return false;
        if (!GetTokenInformation(user.Token, 30, field, field.Length, out _) || BitConverter.ToInt32(field) != 0) return false;
        async Task<bool> Denied(IPAddress address, int port, bool allowTimeout)
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await probe.ConnectAsync(address, port, stop.Token); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied) { return true; }
            // WFP silently drops cross-container loopback on some Windows builds.
            // The launcher holds this particular listener open for the entire check.
            catch (OperationCanceledException) when (allowTimeout && stop.IsCancellationRequested) { return true; }
            catch (SocketException e) when (allowTimeout && e.SocketErrorCode == SocketError.TimedOut) { return true; }
            return false;
        }
        return await Denied(IPAddress.Parse("192.0.2.1"), 443, false) && await Denied(IPAddress.Loopback, probePort, true);
    }

    static async Task Serve(Socket game, int port, UnixDomainSocketEndPoint endpoint, SemaphoreSlim capacity)
    {
        using (game)
        try
        {
            using var ipc = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await ipc.ConnectAsync(endpoint, limit.Token);
            using var stream = new NetworkStream(ipc, false);
            await RelayWire.SendPort(stream, port, limit.Token);
            await RelayWire.Bridge(game, ipc, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        finally { capacity.Release(); }
    }

    static async Task Listen(Socket listener, UnixDomainSocketEndPoint endpoint, SemaphoreSlim capacity)
    {
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        while (true)
        {
            var client = await listener.AcceptAsync();
            if (!capacity.Wait(0)) { client.Dispose(); continue; }
            client.NoDelay = true;
            _ = Serve(client, port, endpoint, capacity);
        }
    }

    static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 2 || !ushort.TryParse(args[1], out ushort probePort) || probePort == 0) return 2;
        var listeners = new List<Socket>();
        try
        {
            if (!await IsOffline(probePort)) return 3;
            var endpoint = new UnixDomainSocketEndPoint(args[0]);
            foreach (int port in RelayWire.Ports)
            {
                var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listeners.Add(listener);
                listener.ExclusiveAddressUse = true;
                listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
                listener.Listen(64);
            }
            using var control = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await control.ConnectAsync(endpoint);
            using var wire = new NetworkStream(control, false);
            await RelayWire.SendPort(wire, 0, CancellationToken.None);
            using var capacity = new SemaphoreSlim(RelayWire.Limit);
            var loops = listeners.Select(s => Listen(s, endpoint, capacity)).ToList();
            var closed = wire.ReadAsync(new byte[1]).AsTask();
            loops.Add(closed);
            var ended = await Task.WhenAny(loops);
            await ended;
            return ended == closed ? 0 : 4;
        }
        catch (SocketException e) { return e.NativeErrorCode; }
        catch { return 5; }
        finally { foreach (var socket in listeners) socket.Dispose(); }
    }
}
