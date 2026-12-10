using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace EveSharper.Launcher;

// Configuration for the server process. Only Sharper opens a network listener or reads the key.
internal sealed record WorldSharing(string? Address, [property: System.Text.Json.Serialization.JsonRequired] bool RequireTls, string? CertificateFile, string? KeyFile)
{
    static IEnumerable<UnicastIPAddressInformation> Interfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and <= 32);
    internal static IPAddress[] LanAddresses() => Interfaces().Select(u => u.Address).Distinct().ToArray();

    internal static string? ConfigureServer(ProcessStartInfo info, WorldSharing? choice, IPAddress? bind)
    {
        const string prefix = "EVESHARPER_EveSharper__ExternalPlayerListener__";
        info.Environment[prefix + "Enabled"] = bind == null ? "false" : "true";
        if (bind == null) return null;
        if (choice?.Address != bind.ToString()) throw new IOException("Choose the interface for your world.");
        if (choice.RequireTls && (string.IsNullOrWhiteSpace(choice.CertificateFile) || string.IsNullOrWhiteSpace(choice.KeyFile)))
            throw new IOException("Select the server certificate and private key before enabling TLS.");
        var local = Interfaces().FirstOrDefault(u => u.Address.Equals(bind)) ?? throw new IOException("The selected interface is no longer available.");
        var bytes = bind.GetAddressBytes();
        for (int i = 0; i < bytes.Length; i++) bytes[i] &= (byte)(255 << (8 - Math.Clamp(local.PrefixLength - i * 8, 0, 8)));
        info.Environment[prefix + "AllowedNetwork"] = $"{new IPAddress(bytes)}/{local.PrefixLength}";
        info.Environment[prefix + "ListenAddress"] = bind.ToString();
        info.Environment[prefix + "Port"] = "26000";
        info.Environment[prefix + "UseTls"] = choice.RequireTls ? "true" : "false";
        if (choice.RequireTls)
        {
            info.Environment[prefix + "CertificateFile"] = Path.GetFullPath(choice.CertificateFile!);
            info.Environment[prefix + "KeyFile"] = Path.GetFullPath(choice.KeyFile!);
        }
        return $"EveSharper.PlayerConnection/1 ready {bind}:26000 {(choice.RequireTls ? "tls" : "plaintext")}";
    }
}
