using System.Diagnostics;
using System.Security.Cryptography;
using LocalShare.Core;
using Xunit.Abstractions;

namespace LocalShare.Tests;

/// <summary>Mac kojem sustav ne dopušta nijednu odlaznu vezu i PC koji se na njega može spojiti.</summary>
public sealed class LinkTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "localshare-veza-" + Guid.NewGuid().ToString("N"));
    private LocalShareNode _mac = null!, _pc = null!;
    private volatile bool _blocked = true;

    private async Task<LocalShareNode> StartAsync(string name, Func<bool>? blocked = null, int port = 0)
    {
        var node = new LocalShareNode(new NodeOptions
        {
            DataDir = Path.Combine(_dir, name, "podaci"), DefaultReceiveFolder = Path.Combine(_dir, name, "primljeno"),
            PreferredPort = port, LoopbackOnly = true, OutgoingBlocked = blocked,
        });
        node.Settings.DeviceName = name;
        node.PairingStarted += s => s.Confirm();
        node.OfferReceived += o => o.Accept();
        await node.StartAsync();
        return node;
    }

    public async Task InitializeAsync()
    {
        _mac = await StartAsync("mac", () => _blocked);
        _pc = await StartAsync("pc");
        await _pc.AddManualAsync($"127.0.0.1:{_mac.Port}");
        await WaitAsync(() => Pc is { Status: PeerStatus.Online, Linked: true });
    }

    private Peer? Pc => _mac.Peers.FirstOrDefault(p => p.Id == _pc.Id);

    public async Task DisposeAsync()
    {
        var sw = Stopwatch.StartNew();
        await _mac.DisposeAsync();
        await _pc.DisposeAsync();
        Assert.True(sw.Elapsed.TotalSeconds < 6, "Otvorene veze ne smiju usporiti gašenje.");
        Directory.Delete(_dir, recursive: true);
    }

    private static async Task WaitAsync(Func<bool> condition, int seconds = 40)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed.TotalSeconds < seconds) await Task.Delay(50);
        Assert.True(condition(), "Uvjet se nije ispunio na vrijeme.");
    }

    [Fact]
    public async Task BlokiranoRačunaloUparujeIŠaljeVelikuDatoteku()
    {
        Assert.Equal(_mac.Port, _pc.Peers.Single(p => p.Id == _mac.Id).Port);
        Assert.Equal(PairingOutcome.Paired, await _mac.PairAsync(_pc.Id));
        var big = Path.Combine(_dir, "velika.bin");
        await using (var f = File.Create(big))
            for (var i = 0; i < 300; i++) f.Write(RandomNumberGenerator.GetBytes(1 << 20));
        var sw = Stopwatch.StartNew();
        var t = _mac.Send(_pc.Id, [big]);
        await WaitAsync(() => !t.IsActive);
        output.WriteLine($"{300 / sw.Elapsed.TotalSeconds:F0} MB/s");
        Assert.True(t.State == TransferState.Completed, t.Error);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(big)), SHA256.HashData(File.ReadAllBytes(Path.Combine(_pc.Settings.ReceiveFolder, "velika.bin"))));

        // Drugi smjer i dalje ide izravno, a adresa Maca se nije pokvarila zahtjevima koji su stigli kroz vezu.
        var back = _pc.Send(_mac.Id, [big]);
        await WaitAsync(() => !back.IsActive);
        Assert.Equal(TransferState.Completed, back.State);
        Assert.False(_pc.Peers.Single(p => p.Id == _mac.Id).Linked);
        await Task.Delay(12_000); // jedan krug provjera
        Assert.Equal(PeerStatus.Online, Pc!.Status);
        Assert.DoesNotContain(_pc.Peers, p => p.Id == _pc.Id);
    }

    [Fact]
    public async Task SinkronizacijaUObaSmjera_PreživiGašenjeIOdblokiranje()
    {
        await _pc.PairAsync(_mac.Id);
        string a = Path.Combine(_dir, "naMacu"), b = Path.Combine(_dir, "naPcu");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        _pc.SyncInvited += i => i.Accept(b);
        await _mac.CreateSyncAsync(_pc.Id, a, SyncDirection.Both, false);
        File.WriteAllText(Path.Combine(a, "s-maca.txt"), "1");
        File.WriteAllText(Path.Combine(b, "s-pca.txt"), "2");
        await WaitAsync(() => File.Exists(Path.Combine(b, "s-maca.txt")) && File.Exists(Path.Combine(a, "s-pca.txt")));

        var port = _pc.Port;
        await _pc.DisposeAsync();
        await WaitAsync(() => Pc is not { Status: PeerStatus.Online });
        File.WriteAllText(Path.Combine(a, "dok-je-ugašen.txt"), "3");
        _pc = await StartAsync("pc", port: port);
        await WaitAsync(() => File.Exists(Path.Combine(b, "dok-je-ugašen.txt")), 60);
        Assert.True(Pc!.Linked);

        _blocked = false; // korisnik je dopustio lokalnu mrežu: prelazi na izravnu vezu
        await WaitAsync(() => Pc is { Status: PeerStatus.Online, Linked: false });
        File.WriteAllText(Path.Combine(a, "izravno.txt"), "4");
        await WaitAsync(() => File.Exists(Path.Combine(b, "izravno.txt")));
    }

    [Fact]
    public async Task PrekidUsredSlanjaKrozVezuPočistiOboje()
    {
        await _mac.PairAsync(_pc.Id);
        var big = Path.Combine(_dir, "velika.bin");
        await using (var f = File.Create(big)) f.SetLength(3L << 30);
        var t = _mac.Send(_pc.Id, [big]);
        await WaitAsync(() => t.DoneBytes > 20_000_000);
        t.Cancel();
        await WaitAsync(() => !t.IsActive);
        Assert.Equal(TransferState.Cancelled, t.State);
        await WaitAsync(() => Directory.GetFileSystemEntries(_pc.Settings.ReceiveFolder).Length == 0);
        var small = Path.Combine(_dir, "mala.txt");
        File.WriteAllText(small, "x");
        var again = _mac.Send(_pc.Id, [small]);
        await WaitAsync(() => !again.IsActive);
        Assert.Equal(TransferState.Completed, again.State);
    }
}
