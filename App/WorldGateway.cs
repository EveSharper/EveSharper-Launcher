using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

// For external hosting, a standard TLS TCP reverse proxy can terminate public TLS at this listener.
internal sealed class WorldGateway : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly TcpListener listener;
    readonly Task accepting;
    readonly string crypto;
    readonly X509Certificate2? certificate;
    readonly HashSet<Task> clients = [];
    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal static IPAddress[] LanAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork && WorldEndpoint.Private(a)).Distinct().ToArray();

    internal WorldGateway(IPAddress bind, int port, string crypto, X509Certificate2? certificate = null)
    {
        if (certificate == null && !WorldEndpoint.Private(bind)) throw new IOException("Choose a local interface for the world gateway.");
        this.crypto = crypto;
        this.certificate = certificate;
        listener = new TcpListener(bind, port);
        listener.Start(64);
        accepting = Accept();
    }
    async Task Accept()
    {
        try
        {
            while (true)
            {
                var socket = await listener.AcceptSocketAsync(stop.Token);
                clients.RemoveWhere(t => t.IsCompleted);
                if (clients.Count >= RelayWire.Limit) { socket.Dispose(); continue; }
                clients.Add(Serve(socket, stop.Token));
            }
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    async Task Serve(Socket socket, CancellationToken token)
    {
        using var wire = new NetworkStream(socket, true);
        if (certificate == null && socket.RemoteEndPoint is IPEndPoint peer && !WorldEndpoint.Private(peer.Address)) return;
        using var tls = certificate == null ? null : new SslStream(wire, true);
        Stream stream = tls != null ? tls : wire;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (tls != null)
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
            var header = new byte[5]; await stream.ReadExactlyAsync(header, timeout.Token);
            if (header[0] != 'E' || header[1] != 'S' || header[2] != 1) return;
            int port = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(3));
            if (port == 0)
            {
                byte[] info = [(byte)'E', (byte)'S', (byte)'1', crypto == "Placebo" ? (byte)1 : (byte)2];
                await stream.WriteAsync(info, timeout.Token); return;
            }
            if (!RelayWire.Ports.Contains(port)) return;
            using var upstream = new TcpClient { NoDelay = true };
            await upstream.ConnectAsync(RelayWire.HostAddress, port, timeout.Token);
            await stream.WriteAsync("ES1"u8.ToArray(), timeout.Token);
            await WorldEndpoint.Pump(stream, upstream.GetStream(), token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or AuthenticationException) { }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); listener.Stop();
        try { await accepting; await Task.WhenAll(clients); }
        finally { stop.Dispose(); }
    }
}
