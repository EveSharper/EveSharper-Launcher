using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EveSharper.LocalPlay;

namespace EveSharper.Launcher;

[SupportedOSPlatform("windows")]
internal static class ExistingLocalServer
{
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable(byte[]? table, ref int length, bool sorted,
        int addressFamily, int tableClass, uint reserved);

    internal static string? SettingsBesideHost(Process server)
    {
        if (!server.ProcessName.Equals("EveSharper.Host", StringComparison.OrdinalIgnoreCase)) return null;
        // A framework-hosted server runs under dotnet.exe; its runtime directory is not the world's configuration.
        try
        {
            if (server.MainModule?.FileName is not { } executable) return null;
            var file = Path.Combine(Path.GetDirectoryName(executable)!, "appsettings.json");
            return File.Exists(file) ? file : null;
        }
        catch (Win32Exception) { return null; }
    }

    internal static Process Find()
    {
        // MIB_TCPTABLE_OWNER_PID contains a row count followed by 24-byte IPv4 rows.
        // Ports are network-endian. The PID belongs to the process holding the listener.
        int length = 0;
        uint result;
        byte[]? table = null;
        do
        {
            if (length > 0) table = new byte[length];
            result = GetExtendedTcpTable(table, ref length, false, 2, 3, 0);
        } while (result == 122);
        if (result != 0 || table == null) throw new Win32Exception((int)result);
        var owners = new Dictionary<int, int>();
        int count = BitConverter.ToInt32(table);
        for (int i = 0; i < count; i++)
        {
            var row = table.AsSpan(4 + 24 * i, 24);
            int port = BinaryPrimitives.ReadUInt16BigEndian(row[8..]);
            if (!RelayWire.Ports.Contains(port)) continue;
            var address = new IPAddress(row.Slice(4, 4));
            if (address.Equals(RelayWire.HostAddress)) owners[port] = BitConverter.ToInt32(row[20..]);
            else if (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.Any))
                throw new IOException($"Port {port} is already in use on the client's loopback address. This PC mode requires Sharper's local services on {RelayWire.HostAddress}.");
        }
        if (owners.Count != RelayWire.Ports.Length || owners.Values.Distinct().Count() != 1)
            throw new IOException($"Start a local plaintext Sharper server with all six services on {RelayWire.HostAddress}, then press Play.");
        var process = Process.GetProcessById(owners.Values.First());
        try
        {
            if (process.HasExited || !(process.ProcessName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
                process.ProcessName.Equals("EveSharper.Host", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The local listeners do not belong to a running Sharper host.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }
}
