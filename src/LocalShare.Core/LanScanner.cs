using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LocalShare.Core;

/// <summary>
/// Rezerva za mDNS: pita svaku adresu u kućnoj mreži sluša li na njoj LocalShare. Radi i kad usmjerivač
/// ili macOS ne propuštaju multicast.
/// </summary>
internal static class LanScanner
{
    /// <summary>Sve adrese u istoj podmreži, najviše 254 oko naše (veće mreže se ne pretražuju cijele).</summary>
    public static IReadOnlyList<IPAddress> Neighbours(IPAddress own, int prefixLength)
    {
        var me = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(own.GetAddressBytes());
        var prefix = Math.Clamp(prefixLength, 24, 32);
        var mask = uint.MaxValue << (32 - prefix);
        if (prefix >= 31) return [];
        var result = new List<IPAddress>();
        for (var a = (me & mask) + 1; a < (me | ~mask); a++)
        {
            if (a == me) continue;
            var bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, a);
            result.Add(new IPAddress(bytes));
        }
        return result;
    }

    public static IReadOnlyList<IPAddress> LocalNeighbours()
    {
        var local = LocalShareNode.LocalAddresses();
        return [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => local.Contains(a.Address) && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .SelectMany(a => Neighbours(a.Address, a.PrefixLength))
            .Distinct()];
    }

    /// <summary>Vraća adrese na kojima je priključak otvoren.</summary>
    public static async Task<IReadOnlyList<IPAddress>> FindOpenAsync(IEnumerable<IPAddress> targets, int port, CancellationToken ct)
    {
        var open = new ConcurrentBag<IPAddress>();
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, async (ip, token) =>
        {
            if (await TryConnectAsync(ip, port, TimeSpan.FromSeconds(1), token) == SocketError.Success) open.Add(ip);
        });
        return [.. open];
    }

    /// <summary>
    /// macOS bez dopuštenja za lokalnu mrežu odmah vraća "No route to host", čak i za usmjerivač koji sigurno postoji.
    /// </summary>
    public static async Task<bool> IsBlockedByMacAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var gateways = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses).Select(g => g.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).Distinct().ToList();
        if (gateways.Count == 0) return false;
        foreach (var gateway in gateways)
            if (await TryConnectAsync(gateway, 80, TimeSpan.FromSeconds(2), ct) is not (SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.AccessDenied))
                return false;
        return true;
    }

    private static async Task<SocketError> TryConnectAsync(IPAddress ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, port), limit.Token);
            return SocketError.Success;
        }
        catch (SocketException e) { return e.SocketErrorCode; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return SocketError.TimedOut; }
    }
}
