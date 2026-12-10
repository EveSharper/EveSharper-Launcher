using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using EveSharper.Launcher;
using EveSharper.LocalPlay;

internal static class WorldTransportChecks
{
    internal static async Task Run(string directory)
    {
        var process = new System.Diagnostics.ProcessStartInfo();
        const string prefix = "EVESHARPER_EveSharper__ExternalPlayerListener__";
        if (WorldSharing.ConfigureServer(process, null, null) != null || process.Environment[prefix+"Enabled"]!="false")
            throw new Exception("Off must explicitly disable the server listener.");
        foreach (var ip in WorldSharing.LanAddresses().Take(1))
        {
            foreach (bool mode in new[]{ false, true })
            {
                var wanted = new WorldSharing(ip.ToString(), mode, Path.Combine(directory,"cert.pem"), Path.Combine(directory,"key.pem"));
                string? ready = WorldSharing.ConfigureServer(process, wanted, ip);
                if (ready != $"EveSharper.PlayerConnection/1 ready {ip}:26000 {(mode ? "tls" : "plaintext")}" ||
                    process.Environment[prefix+"Enabled"]!="true" || process.Environment[prefix+"UseTls"]!=(mode ? "true" : "false") ||
                    !System.Net.IPNetwork.Parse(process.Environment[prefix+"AllowedNetwork"]!).Contains(ip))
                    throw new Exception("Wrong Sharper process configuration.");
            }
        }
        try { JsonSerializer.Deserialize<WorldSharing>("""{"Address":"127.0.0.1"}"""); throw new Exception("Missing host TLS choice accepted."); }
        catch (JsonException) { }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var leaf = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = new X509Certificate2(leaf.Export(X509ContentType.Pkcs12));
        await using var secure = new GreetingFixture(certificate);
        await using var plain = new GreetingFixture(null);
        var endpoint = await WorldEndpoint.Connect("127.0.0.1", plain.Port, false, token);
        if (endpoint.Tls || endpoint.CryptoPack != "CryptoAPI") throw new Exception("Explicit plaintext did not connect.");
        await MustRefuse(() => WorldEndpoint.Connect("127.0.0.1", plain.Port, true, token));
        await MustRefuse(() => WorldEndpoint.Connect("127.0.0.1", secure.Port, false, token));
        await MustRefuse(() => WorldEndpoint.Connect("localhost", secure.Port, true, token));

        // The temporary certificate is trusted only by this test stream. Production connections
        // exercise the default OS trust above. Neither the launcher nor the test installs a root.
        var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        chain.CustomTrustStore.Add(leaf);
        var encrypted = await WorldEndpoint.ConnectCore("localhost", secure.Port, true, token, chain);
        if (!encrypted.Tls || encrypted.CryptoPack != "Placebo") throw new Exception("TLS world did not answer.");
        await MustRefuse(() => WorldEndpoint.ConnectCore("127.0.0.1", secure.Port, true, token, chain));
        Console.WriteLine("World transport passed: TLS, plaintext, both mismatches, certificate trust, hostname verification and server process configuration.");
    }

    // A test-only greeting. It never routes game traffic.
    sealed class GreetingFixture : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new();
        readonly Task run;
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal GreetingFixture(X509Certificate2? cert)
        {
            listener.Start();
            run = RunFixture(cert);
        }
        async Task RunFixture(X509Certificate2? cert)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var socket = await listener.AcceptTcpClientAsync(stop.Token);
                    using var stream = socket.GetStream();
                    using var tls = cert == null ? null : new SslStream(stream, true);
                    if (tls != null) await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=cert},stop.Token);
                    Stream wire = (Stream?)tls ?? stream;
                    byte[] hello = new byte[5]; await wire.ReadExactlyAsync(hello,stop.Token);
                    if(hello.AsSpan().SequenceEqual(new byte[]{69,83,1,0,0}))
                        await wire.WriteAsync(new byte[]{69,83,49,cert == null ? (byte)2 : (byte)1},stop.Token);
                }
                catch(Exception e) when (e is IOException or SocketException or AuthenticationException or OperationCanceledException) { }
            }
        }
        public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); await run; stop.Dispose(); }
    }

    static async Task MustRefuse(Func<Task> connect)
    {
        try { await connect(); }
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException) { return; }
        throw new Exception("Connection succeeded with the wrong security setting.");
    }
}
