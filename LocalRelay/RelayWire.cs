using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace EveSharper.LocalPlay;

internal static class RelayWire
{
    // Chat, game, images, proxy and gateway. Sharper's Compose stack publishes nothing on 26004.
    internal static readonly int[] Ports = [5222, 26000, 26001, 26002, 26003];
    internal static readonly IPAddress HostAddress = IPAddress.Parse("127.0.0.2");
    internal const int Limit = 192;

    internal static async Task SendPort(NetworkStream stream, int port, CancellationToken token)
    {
        var header = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(header, checked((ushort)port));
        await stream.WriteAsync(header, token);
    }

    internal static async Task<int> ReadPort(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, token);
        return BinaryPrimitives.ReadUInt16BigEndian(header);
    }

    // EOF on one side ends only that direction. HTTP, XMPP and the game can
    // still deliver the remainder of their response on the opposite stream.
    internal static async Task Bridge(Socket left, Socket right, CancellationToken token)
    {
        using var a = new NetworkStream(left, false);
        using var b = new NetworkStream(right, false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Copy(NetworkStream from, NetworkStream to, Socket destination)
        {
            try
            {
                await from.CopyToAsync(to, 32768, stop.Token);
                destination.Shutdown(SocketShutdown.Send);
            }
            catch { stop.Cancel(); throw; }
        }
        await Task.WhenAll(Copy(a,b,right), Copy(b,a,left));
    }
}
