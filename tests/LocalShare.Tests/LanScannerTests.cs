using System.Net;
using System.Net.Sockets;
using LocalShare.Core;

namespace LocalShare.Tests;

public class LanScannerTests
{
    [Fact]
    public void SusjediSuCijelaMrežaBezNas()
    {
        var n = LanScanner.Neighbours(IPAddress.Parse("192.168.0.4"), 24);
        Assert.Equal(253, n.Count);
        Assert.Equal("192.168.0.1", n[0].ToString());
        Assert.Equal("192.168.0.254", n[^1].ToString());
        Assert.DoesNotContain(IPAddress.Parse("192.168.0.4"), n);
    }

    [Theory]
    [InlineData("10.1.2.3", 8, 253)] // velika mreža: samo naš dio
    [InlineData("192.168.1.255", 16, 254)] // naša je adresa ovdje obična, ali izvan pretraženog raspona
    [InlineData("192.168.0.5", 30, 1)]
    [InlineData("192.168.0.5", 32, 0)]
    public void OgraničavaRaspon(string ip, int prefix, int count) => Assert.Equal(count, LanScanner.Neighbours(IPAddress.Parse(ip), prefix).Count);

    [Fact]
    public async Task NalaziSamoOtvorene()
    {
        using var listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var found = await LanScanner.FindOpenAsync([IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.3")], port, default);
        Assert.Equal("127.0.0.2", Assert.Single(found).ToString());
    }
}
