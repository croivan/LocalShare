using System.Net;
using System.Net.Sockets;
using System.Text;
using Makaretu.Dns;

namespace LocalShare.Core;

internal sealed record Announcement(string Id, string Name, IPAddress Address, int Port, bool Leaving);

/// <summary>Oglašavanje i traženje računala preko mDNS-a. Podaci odavde su samo naputak: identitet potvrđuje tek TLS veza.</summary>
internal sealed class Discovery : IDisposable
{
    private const string Service = "_slanje._tcp";
    private readonly MulticastService _mdns = new() { UseIpv6 = false };
    private readonly ServiceDiscovery _sd;
    private ServiceProfile? _profile;

    public event Action<Announcement>? Announced;

    public Discovery()
    {
        _sd = new ServiceDiscovery(_mdns);
        _mdns.AnswerReceived += (_, e) => Read(e);
        _mdns.NetworkInterfaceDiscovered += (_, _) => Query();
    }

    public void Start(string id, string name, int port, IEnumerable<IPAddress> addresses)
    {
        _profile = new ServiceProfile("slanje-" + id[..16], Service, (ushort)port, addresses);
        _profile.AddProperty("id", id);
        _profile.AddProperty("ime", Convert.ToHexString(Encoding.UTF8.GetBytes(name)));
        _sd.Advertise(_profile);
        _mdns.Start();
        Query();
    }

    public void Query()
    {
        try { _sd.QueryServiceInstances(Service); }
        catch (Exception e) when (e is SocketException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void Read(MessageEventArgs e)
    {
        if (e.RemoteEndPoint?.Address is not { AddressFamily: AddressFamily.InterNetwork } address) return;
        var records = e.Message.Answers.Concat(e.Message.AdditionalRecords).ToList();
        foreach (var srv in records.OfType<SRVRecord>())
        {
            var host = srv.Name.ToString();
            if (!host.Contains(Service, StringComparison.OrdinalIgnoreCase)) continue;
            var txt = records.OfType<TXTRecord>().FirstOrDefault(t => t.Name == srv.Name);
            if (txt is null) continue;

            string? id = null, name = null;
            foreach (var s in txt.Strings)
            {
                if (s.StartsWith("id=", StringComparison.Ordinal)) id = s[3..];
                else if (s.StartsWith("ime=", StringComparison.Ordinal)) name = DecodeName(s[4..]);
            }
            if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigitLower) || srv.Port == 0) continue;
            Announced?.Invoke(new Announcement(id, Names.Clean(name, "Nepoznato računalo"), address, srv.Port, srv.TTL == TimeSpan.Zero));
        }
    }

    private static string? DecodeName(string hex)
    {
        try { return Encoding.UTF8.GetString(Convert.FromHexString(hex)); }
        catch (FormatException) { return null; }
    }

    public void Dispose()
    {
        try
        {
            if (_profile is not null) _sd.Unadvertise(_profile);
        }
        catch (Exception e) when (e is SocketException or InvalidOperationException or ObjectDisposedException or AggregateException) { }
        _sd.Dispose();
        _mdns.Dispose();
    }
}
