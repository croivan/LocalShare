using System.Security.Cryptography;
using LocalShare.Core;

namespace LocalShare.Tests;

/// <summary>Dva prava čvora na istom računalu, prava TLS veza i pravi disk.</summary>
public sealed class NodeTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "localshare-test-" + Guid.NewGuid().ToString("N"));
    private LocalShareNode _a = null!, _b = null!;
    private string Inbox => _b.Settings.ReceiveFolder;

    public async Task InitializeAsync()
    {
        _a = await StartAsync("a");
        _b = await StartAsync("b");
        _a.Settings.DeviceName = "Ured";
        _b.Settings.DeviceName = "Dnevni boravak";
    }

    private async Task<LocalShareNode> StartAsync(string name)
    {
        var node = new LocalShareNode(new NodeOptions
        {
            DataDir = Path.Combine(_dir, name, "podaci"), DefaultReceiveFolder = Path.Combine(_dir, name, "primljeno"),
            PreferredPort = 0, LoopbackOnly = true,
        });
        await node.StartAsync();
        return node;
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private Task<Peer> ConnectAsync() => _a.AddManualAsync($"127.0.0.1:{_b.Port}");

    private async Task PairAsync()
    {
        await ConnectAsync();
        void Yes(PairingSession s) => s.Confirm();
        _a.PairingStarted += Yes;
        _b.PairingStarted += Yes;
        Assert.Equal(PairingOutcome.Paired, await _a.PairAsync(_b.Id));
        _a.PairingStarted -= Yes;
        _b.PairingStarted -= Yes;
    }

    private string MakeFile(string relative, int size)
    {
        var path = Path.Combine(_dir, "izvor", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    private static async Task<Transfer> DoneAsync(Transfer t) { await WaitAsync(() => !t.IsActive); return t; }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "Uvjet se nije ispunio na vrijeme.");
    }

    private static void SameContent(string expected, string actual) => Assert.Equal(File.ReadAllBytes(expected), File.ReadAllBytes(actual));
    private void NoLeftovers() => Assert.Empty(Directory.GetDirectories(Inbox, ReceiveSession.StagingPrefix + "*"));
    private PeerClient RawClient(string? expected = null) => new(DeviceIdentity.LoadOrCreate(Path.Combine(_dir, "a", "podaci")), "127.0.0.1", _b.Port, expected ?? _b.Id, "B");

    // ---------- Uparivanje ----------

    [Fact]
    public async Task ObaRačunalaPokažuIstiKodIUpareSe()
    {
        var peer = await ConnectAsync();
        Assert.Equal("Dnevni boravak", peer.Name);
        Assert.Equal(_b.Id, peer.Id);
        PairingSession? sa = null, sb = null;
        _a.PairingStarted += s => sa = s;
        _b.PairingStarted += s => sb = s;
        var pairing = _a.PairAsync(_b.Id);
        await WaitAsync(() => sa is not null && sb is not null);
        Assert.Equal(sa!.Code, sb!.Code);
        Assert.Matches("^[0-9]{6}$", sa.Code);

        sa.Confirm();
        await Task.Delay(100);
        Assert.Null(_a.Settings.Find(_b.Id)); // jedna potvrda nije dovoljna
        Assert.Null(_b.Settings.Find(_a.Id));
        sb.Confirm();
        Assert.Equal(PairingOutcome.Paired, await pairing);
        Assert.Equal("Dnevni boravak", _a.Settings.Find(_b.Id)!.Name);
        Assert.Equal("Ured", _b.Settings.Find(_a.Id)!.Name);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OdbijanjeSBiloKojeStraneNeUparuje(bool aConfirms, bool bConfirms)
    {
        await ConnectAsync();
        PairingSession? sb = null;
        _a.PairingStarted += s => { if (aConfirms) s.Confirm(); else s.Reject(); };
        _b.PairingStarted += s => { sb = s; if (bConfirms) s.Confirm(); else s.Reject(); };
        Assert.Equal(PairingOutcome.Rejected, await _a.PairAsync(_b.Id));
        await sb!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_a.Settings.Devices);
        Assert.Empty(_b.Settings.Devices);

        // Nakon odbijanja može se odmah pokušati ponovno.
        Assert.Equal(PairingOutcome.Rejected, await _a.PairAsync(_b.Id));
    }

    [Fact]
    public async Task KriviBrojNakonObvezePrekidaUparivanje()
    {
        using var raw = RawClient();
        var shown = false;
        _b.PairingStarted += _ => shown = true;
        var start = await raw.PostAsync<PairStartReply>("/api/pair/start", new PairStartDto(PairingCode.Commit(new byte[32]), "Zločko"), default);
        var other = new byte[32];
        other[0] = 1;
        await Assert.ThrowsAsync<PeerException>(() => raw.PostAsync("/api/pair/reveal", new PairRevealDto(start.Session, other), default));
        Assert.False(shown);
    }

    [Fact]
    public async Task OdbijaRačunaloSKrivimIdentitetom()
    {
        using var raw = RawClient(new string('0', 64));
        await Assert.ThrowsAsync<PeerException>(() => raw.PostAsync<HelloDto>("/api/hello", new HelloDto("A", 1), default));
    }

    [Fact]
    public async Task NeupareniNeMožeSlati()
    {
        using var raw = RawClient();
        var offered = false;
        _b.OfferReceived += _ => offered = true;
        var e = await Assert.ThrowsAsync<PeerException>(() => raw.PostAsync<OfferReply>("/api/transfer/offer",
            new OfferDto([new FileEntry("a.txt", 1, DateTime.UtcNow)], []), default));
        Assert.Equal(ErrorCodes.NotPaired, e.Code);
        Assert.False(offered);
    }

    // ---------- Slanje ----------

    [Fact]
    public async Task ŠaljeDatotekeIMapeINištaNePrepisuje()
    {
        await PairAsync();
        var file = MakeFile("ponuda č.pdf", 700_001);
        var empty = MakeFile("prazno.txt", 0);
        var inner = MakeFile("Slike/ljeto/more.jpg", 300_000);
        Directory.CreateDirectory(Path.Combine(_dir, "izvor", "Slike", "prazna mapa"));
        File.SetLastWriteTimeUtc(file, new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc));
        IncomingOffer? offer = null;
        _b.OfferReceived += o => { offer = o; o.Accept(); };
        string[] paths = [file, empty, Path.Combine(_dir, "izvor", "Slike")];

        var sent = await DoneAsync(_a.Send(_b.Id, paths));
        Assert.Equal((TransferState.Completed, null), (sent.State, sent.Error));
        Assert.Empty(sent.Problems);
        Assert.Equal((3, 1_000_001L), (offer!.FileCount, offer.TotalBytes));
        Assert.Equal(sent.TotalBytes, sent.DoneBytes);
        SameContent(file, Path.Combine(Inbox, "ponuda č.pdf"));
        SameContent(inner, Path.Combine(Inbox, "Slike", "ljeto", "more.jpg"));
        Assert.Equal(0, new FileInfo(Path.Combine(Inbox, "prazno.txt")).Length);
        Assert.True(Directory.Exists(Path.Combine(Inbox, "Slike", "prazna mapa")));
        Assert.Equal(2020, File.GetLastWriteTimeUtc(Path.Combine(Inbox, "ponuda č.pdf")).Year);

        File.WriteAllText(Path.Combine(Inbox, "ponuda č.pdf"), "moje");
        await DoneAsync(_a.Send(_b.Id, paths));
        Assert.Equal("moje", File.ReadAllText(Path.Combine(Inbox, "ponuda č.pdf")));
        SameContent(file, Path.Combine(Inbox, "ponuda č (2).pdf"));
        SameContent(inner, Path.Combine(Inbox, "Slike (2)", "ljeto", "more.jpg"));
        NoLeftovers();
    }

    [Fact]
    public async Task OdbijenaPonudaNeOstavljaNišta()
    {
        await PairAsync();
        _b.OfferReceived += o => o.Reject();
        var t = await DoneAsync(_a.Send(_b.Id, [MakeFile("a.bin", 10)]));
        Assert.Equal(TransferState.Failed, t.State);
        Assert.Contains("odbijeno", t.Error);
        Assert.Empty(Directory.GetFileSystemEntries(Inbox));
    }

    [Fact]
    public async Task AutomatskiPrimitakNePita()
    {
        await PairAsync();
        _b.Settings.Update(_a.Id, d => d with { AutoAccept = true });
        var asked = false;
        _b.OfferReceived += _ => asked = true;
        Assert.Equal(TransferState.Completed, (await DoneAsync(_a.Send(_b.Id, [MakeFile("a.bin", 10)]))).State);
        Assert.False(asked);
    }

    [Fact]
    public async Task PošiljateljOdustajePrijeOdgovora()
    {
        await PairAsync();
        IncomingOffer? offer = null;
        _b.OfferReceived += o => offer = o;
        var t = _a.Send(_b.Id, [MakeFile("a.bin", 10)]);
        await WaitAsync(() => offer is not null);
        t.Cancel();
        Assert.False(await offer!.Decision.WaitAsync(TimeSpan.FromSeconds(5))); // pitanje nestaje
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrekidUsredPrijenosa(bool senderCancels)
    {
        await PairAsync();
        Transfer? received = null;
        _b.OfferReceived += o => o.Accept();
        _b.TransferAdded += t => received = t;
        var big = MakeFile("veliko.bin", 1);
        using (var f = File.OpenWrite(big)) f.SetLength(2L << 30);
        var sent = _a.Send(_b.Id, [big]);
        await WaitAsync(() => received is { DoneBytes: > 1_000_000 });
        (senderCancels ? sent : received!).Cancel();
        await DoneAsync(sent);
        await DoneAsync(received!);
        if (senderCancels)
        {
            Assert.Equal(TransferState.Cancelled, sent.State);
            Assert.Contains("prekinuto", received!.Error);
        }
        else
        {
            Assert.Equal(TransferState.Failed, sent.State);
            Assert.Contains("prekinut na tom računalu", sent.Error);
        }
        await WaitAsync(() => Directory.GetFileSystemEntries(Inbox).Length == 0);
    }

    [Fact]
    public async Task ZaključanaDatotekaSePreskačeAOstaleStižu()
    {
        await PairAsync();
        _b.OfferReceived += o => o.Accept();
        var locked = MakeFile("zaključana.bin", 10);
        var ok = MakeFile("dobra.bin", 10);
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.ReadWrite : FileShare.None);
        var t = await DoneAsync(_a.Send(_b.Id, [locked, ok]));
        Assert.Equal(TransferState.Completed, t.State);
        Assert.Contains("drugi program", Assert.Single(t.Problems));
        SameContent(ok, Path.Combine(Inbox, "dobra.bin"));
    }

    [Fact]
    public async Task MacAplikacijaNakonSlanjaSmijeSePokrenuti()
    {
        await PairAsync();
        _b.OfferReceived += o => o.Accept();
        byte[] machO = [0xCF, 0xFA, 0xED, 0xFE, 1, 2, 3];
        foreach (var (file, content) in new[] { ("MacOS/Proba", machO), ("MacOS/pomoć", "#!/bin/sh"u8.ToArray()), ("Info.plist", "<plist/>"u8.ToArray()), ("Resources/prazno", []) })
            File.WriteAllBytes(MakeFile("Proba.app/Contents/" + file, 0), content);
        var loose = MakeFile("program", 0);
        File.WriteAllBytes(loose, machO);

        var t = await DoneAsync(_a.Send(_b.Id, [Path.Combine(_dir, "izvor", "Proba.app"), loose]));
        Assert.Equal(TransferState.Completed, t.State);
        if (OperatingSystem.IsWindows()) return; // dozvole postoje samo na Macu
        bool Runs(string file) => File.GetUnixFileMode(Path.Combine(Inbox, file)).HasFlag(UnixFileMode.UserExecute);
        Assert.True(Runs("Proba.app/Contents/MacOS/Proba"));
        Assert.True(Runs("Proba.app/Contents/MacOS/pomoć"));
        Assert.False(Runs("Proba.app/Contents/Info.plist"));
        Assert.False(Runs("Proba.app/Contents/Resources/prazno"));
        Assert.False(Runs("program"));
    }

    [Fact]
    public async Task UklonjenUređajMoraPonovnoUpariti()
    {
        await PairAsync();
        _b.Forget(_a.Id);
        var t = await DoneAsync(_a.Send(_b.Id, [MakeFile("a.bin", 10)]));
        Assert.Contains("Upari ih ponovno", t.Error);
        Assert.Null(_a.Settings.Find(_b.Id));
    }

    // ---------- Zlonamjeran ili pokvaren pošiljatelj ----------

    [Theory]
    [InlineData("../van.txt")]
    [InlineData("a/../../van.txt")]
    [InlineData("/van.txt")]
    public async Task OdbijaPonuduKojaIzlaziIzMape(string path)
    {
        await PairAsync();
        _b.OfferReceived += o => o.Accept();
        using var raw = RawClient();
        var e = await Assert.ThrowsAsync<PeerException>(() => raw.PostAsync<OfferReply>("/api/transfer/offer",
            new OfferDto([new FileEntry(path, 1, DateTime.UtcNow)], []), default));
        Assert.Equal(ErrorCodes.BadRequest, e.Code);
    }

    [Fact]
    public async Task KriviZbrojIKrivaVeličinaSeOdbacuju()
    {
        await PairAsync();
        _b.OfferReceived += o => o.Accept();
        using var raw = RawClient();
        var reply = await raw.PostAsync<OfferReply>("/api/transfer/offer", new OfferDto([new FileEntry("a.bin", 5, DateTime.UtcNow)], []), default);
        var url = $"/api/transfer/{reply.Transfer}/files/0";
        var bad = await Assert.ThrowsAsync<PeerException>(() => raw.PutAsync(url, new ByteArrayContent(new byte[37]), default));
        Assert.Equal(ErrorCodes.BadChecksum, bad.Code);
        var size = await Assert.ThrowsAsync<PeerException>(() => raw.PutAsync(url, new ByteArrayContent(new byte[99]), default));
        Assert.Equal(ErrorCodes.BadRequest, size.Code);
        Assert.False(File.Exists(Path.Combine(Inbox, "a.bin")));

        byte[] data = [1, 2, 3, 4, 5];
        await raw.PutAsync(url, new ByteArrayContent([.. data, .. SHA256.HashData(data)]), default);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "a.bin")));
        // Ista datoteka se ne može poslati dvaput.
        await Assert.ThrowsAsync<PeerException>(() => raw.PutAsync(url, new ByteArrayContent([.. data, .. SHA256.HashData(data)]), default));
    }

    [Fact]
    public async Task PrevelikaPonudaJavljaDaNemaMjesta()
    {
        await PairAsync();
        using var raw = RawClient();
        var e = await Assert.ThrowsAsync<PeerException>(() => raw.PostAsync<OfferReply>("/api/transfer/offer",
            new OfferDto([new FileEntry("a.bin", 1L << 60, DateTime.UtcNow)], []), default));
        Assert.Equal(ErrorCodes.NoSpace, e.Code);
    }

    // ---------- Ostalo ----------

    [Fact]
    public async Task IdentitetIPostavkePreživeGašenje()
    {
        await PairAsync();
        var id = _a.Id;
        await _a.DisposeAsync();
        _a = await StartAsync("a");
        Assert.Equal(id, _a.Id);
        Assert.Equal("Ured", _a.Settings.DeviceName);
        // Bez mDNS-a: poznato računalo se nađe na zadnjoj poznatoj adresi.
        await WaitAsync(() => _a.Peers.Any(p => p.Id == _b.Id && p.Status == PeerStatus.Online));
    }

    [Fact]
    public async Task RučniUnosObjašnjavaGreške()
    {
        await Assert.ThrowsAsync<PeerException>(() => _a.AddManualAsync("192.168.1"));
        await Assert.ThrowsAsync<PeerException>(() => _a.AddManualAsync("127.0.0.1:99999"));
        Assert.Contains("ovog računala", (await Assert.ThrowsAsync<PeerException>(() => _a.AddManualAsync($"127.0.0.1:{_a.Port}"))).Message);
    }
}
