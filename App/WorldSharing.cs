using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace EveSharper.Launcher;

// The window's saved sharing choice: the home network address players use, and whether they must use TLS with the
// chosen certificate and key. Sharper's world-setup turns it into the world's player listener.
internal sealed record WorldSharing(string? Address, [property: System.Text.Json.Serialization.JsonRequired] bool RequireTls, string? CertificateFile, string? KeyFile)
{
    static IEnumerable<UnicastIPAddressInformation> Interfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and <= 32);
    internal static IPAddress[] LanAddresses() => Interfaces().Select(u => u.Address).Distinct().ToArray();
}
