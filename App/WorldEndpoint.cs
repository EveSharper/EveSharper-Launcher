using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

// One player-selected address serves only the fixed Sharper services. The client cannot request a host.
internal sealed record WorldEndpoint(string Host, IPAddress Address, int Port, bool Tls, string CryptoPack)
{
    internal static bool Private(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip) || (b.Length == 4 ? b[0] == 10 || b[0] == 192 && b[1] == 168 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 : (b[0] & 0xfe) == 0xfc);
    }

    internal static async Task<WorldEndpoint> Connect(string? host, int port, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535)
            throw new IOException("Enter the server’s IP address or hostname and port.");
        host = host.Trim('[', ']');
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, limit.Token);
            // Use public TLS for named servers unless the name resolves exclusively to private addresses.
            bool tls = !addresses.All(Private);
            foreach (var address in addresses.OrderBy(a => a.AddressFamily != AddressFamily.InterNetwork))
            {
                var endpoint = new WorldEndpoint(host, address, port, tls, "");
                try
                {
                    using var stream = await endpoint.Open(0, limit.Token);
                    var reply = new byte[1];
                    await stream.ReadExactlyAsync(reply, limit.Token);
                    return endpoint with { CryptoPack = reply[0] switch { 1 => "Placebo", 2 => "CryptoAPI", _ => throw new IOException("Unsupported server login mode.") } };
                }
                catch (SocketException) { }
            }
            throw new IOException($"Could not reach an EveSharper world at {host}:{port}. Check the address and whether the host allows connections.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException($"The world at {host}:{port} did not respond."); }
    }

    internal async Task<Stream> Open(int service, CancellationToken token)
    {
        var socket = new Socket(Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(Address, Port, token);
            stream = new NetworkStream(socket, true);
            if (Tls)
            {
                var secure = new SslStream(stream);
                stream = secure;
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, token);
            }
            byte[] hello = [(byte)'E', (byte)'S', 1, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(3), checked((ushort)service));
            await stream.WriteAsync(hello, token);
            var ok = new byte[3]; await stream.ReadExactlyAsync(ok, token);
            if (!ok.AsSpan().SequenceEqual("ES1"u8)) throw new IOException("This address is not serving an EveSharper world connection.");
            return stream;
        }
        catch { stream?.Dispose(); socket.Dispose(); throw; }
    }

    internal static async Task Pump(Stream a, Stream b, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Copy(Stream from, Stream to)
        {
            try
            {
                await from.CopyToAsync(to, 32768, stop.Token);
                if (to is SslStream secure) await secure.ShutdownAsync();
                else if (to is NetworkStream network) network.Socket.Shutdown(SocketShutdown.Send);
            }
            catch { stop.Cancel(); throw; }
        }
        await Task.WhenAll(Copy(a,b), Copy(b,a));
    }
}
