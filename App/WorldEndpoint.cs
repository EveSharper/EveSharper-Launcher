using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

// One player-selected address serves only the fixed Sharper services. The client cannot request a host.
internal sealed record WorldEndpoint(string Host, IPAddress Address, int Port, bool Tls, string CryptoPack)
{
    // The launcher uses system trust. Checks can trust an ephemeral CA on their own streams.
    private X509ChainPolicy? ChainPolicy { get; init; }
    private byte[]? ExpectedKey { get; init; }
    internal static Task<WorldEndpoint> Connect(string? host, int port, bool requireTls, CancellationToken token) =>
        ConnectCore(host, port, requireTls, token, null);

    internal static Task<WorldEndpoint> ConnectCore(string? host, int port, bool requireTls, CancellationToken token, X509ChainPolicy? trust) =>
        ConnectVerified(host,port,requireTls,token,trust,null);

    internal static Task<WorldEndpoint> ConnectWithPin(string? host, int port, bool requireTls, CancellationToken token, string? pin)
    {
        if (string.IsNullOrEmpty(pin)) return Connect(host,port,requireTls,token);
        if (!requireTls || pin.Length != 64 || !pin.All(Uri.IsHexDigit))
            throw new IOException("Invalid saved server fingerprint. Ask the host for fresh connection details.");
        return ConnectVerified(host,port,true,token,null,Convert.FromHexString(pin));
    }

    private static async Task<WorldEndpoint> ConnectVerified(string? host, int port, bool requireTls, CancellationToken token, X509ChainPolicy? trust, byte[]? pin)
    {
        if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535)
            throw new IOException("Enter the server’s IP address or hostname and port.");
        host = host.Trim('[', ']');
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, limit.Token);
            foreach (var address in addresses.OrderBy(a => a.AddressFamily != AddressFamily.InterNetwork))
            {
                var endpoint = new WorldEndpoint(host, address, port, requireTls, "") { ChainPolicy = trust, ExpectedKey = pin };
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
                try
                {
                    var auth = new SslClientAuthenticationOptions { TargetHost = Host, CertificateChainPolicy = ChainPolicy };
                    if (ExpectedKey != null) auth.RemoteCertificateValidationCallback = ValidatePinnedWorld;
                    await secure.AuthenticateAsClientAsync(auth, token);
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
                {
                    throw new IOException(ExpectedKey != null
                        ? "Could not verify this world's certificate. Ask the host for fresh connection details."
                        : "TLS connection failed. Check the server name, certificate and encryption setting with the host. No unencrypted connection was attempted.", ex);
                }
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

    private bool ValidatePinnedWorld(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is not X509Certificate2 leaf || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0 ||
            ExpectedKey == null || !CryptographicOperations.FixedTimeEquals(ExpectedKey,SHA256.HashData(leaf.PublicKey.ExportSubjectPublicKeyInfo())))
            return false;
        using var verifier = new X509Chain();
        verifier.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        verifier.ChainPolicy.CustomTrustStore.Add(leaf);
        verifier.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        verifier.ChainPolicy.DisableCertificateDownloads = true;
        verifier.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // A world-generated, self-signed leaf has no revocation service.
        return verifier.Build(leaf) && verifier.ChainElements.Count == 1;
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
