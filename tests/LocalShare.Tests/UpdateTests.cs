using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using LocalShare.Core;

namespace LocalShare.Tests;

/// <summary>Paket nadogradnje i njegov put od računala do računala. Ključ i izdanja su izmišljeni.</summary>
public sealed class UpdateTests : IAsyncLifetime
{
    private static readonly string[] Rids = ["win-x64", "osx-arm64", "osx-x64"];
    private static readonly Version Old = new(1, 0, 0), New = new(1, 1, 0);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "localshare-nadogradnja-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly List<LocalShareNode> _nodes = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var n in _nodes) await n.DisposeAsync();
        _key.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static string Public(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    private static byte[] Payload(string rid, Version version) => [.. Encoding.UTF8.GetBytes($"{rid} {version} "), .. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))];

    private string Pack(string target, Version version, ECDsa? key = null)
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "izvor-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        foreach (var rid in Rids) File.WriteAllBytes(Path.Combine(source, rid), Payload(rid, version));
        UpdatePackage.Create(target, version, [.. Rids.Select(r => (r, Path.Combine(source, r)))], key ?? _key);
        return target;
    }

    private string InstallDir(string node) => Path.Combine(_dir, node, "program");
    private string InstalledPackage(string node) => Path.Combine(InstallDir(node), UpdatePackage.FileName);

    private async Task<LocalShareNode> StartAsync(string name, Version? version = null, ECDsa? key = null, Func<bool>? blocked = null, string? releases = null)
    {
        Directory.CreateDirectory(InstallDir(name));
        var node = new LocalShareNode(new NodeOptions
        {
            DataDir = Path.Combine(_dir, name, "podaci"), DefaultReceiveFolder = Path.Combine(_dir, name, "primljeno"),
            PreferredPort = 0, LoopbackOnly = true, OutgoingBlocked = blocked,
            InstallDir = InstallDir(name), Version = version ?? Old, UpdateKey = Public(key ?? _key), Releases = releases,
        });
        _nodes.Add(node);
        node.Settings.DeviceName = name;
        node.PairingStarted += s => s.Confirm();
        await node.StartAsync();
        return node;
    }

    private static async Task PairAsync(LocalShareNode a, LocalShareNode b)
    {
        await a.AddManualAsync($"127.0.0.1:{b.Port}");
        Assert.Equal(PairingOutcome.Paired, await a.PairAsync(b.Id));
    }

    private static async Task WaitAsync(Func<bool> condition, int seconds = 40)
    {
        for (var i = 0; i < seconds * 20 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "Uvjet se nije ispunio na vrijeme.");
    }

    private PeerClient RawClient(string from, LocalShareNode to) =>
        new(DeviceIdentity.LoadOrCreate(Path.Combine(_dir, from, "podaci")), "127.0.0.1", to.Port, to.Id, "B");

    private async Task SameReleaseAsync(UpdatePackage package, Version version)
    {
        Assert.Equal(version, package.Version);
        var target = Path.Combine(_dir, "raspakirano-" + Guid.NewGuid().ToString("N"));
        await package.ExtractAsync(UpdatePackage.CurrentRid, target);
        Assert.Equal(Payload(UpdatePackage.CurrentRid, version), File.ReadAllBytes(target));
    }

    private static void NothingLeft(LocalShareNode node) => Assert.True(!Directory.Exists(node.UpdateDir) || Directory.GetFileSystemEntries(node.UpdateDir).Length == 0);

    // ---------- Paket ----------

    [Fact]
    public async Task PaketVraćaIstoIzdanjeZaSvakiSustav()
    {
        var package = UpdatePackage.Open(Pack(Path.Combine(_dir, "p"), New), Public(_key));
        Assert.Equal(New, package.Version);
        Assert.False(File.Exists(Path.Combine(_dir, "p.part")));
        Assert.Contains(UpdatePackage.CurrentRid, Rids);
        foreach (var rid in Rids)
        {
            Assert.True(package.Supports(rid));
            var target = Path.Combine(_dir, "iz-" + rid);
            await package.ExtractAsync(rid, target);
            Assert.Equal(Payload(rid, New), File.ReadAllBytes(target));
        }
        Assert.False(package.Supports("linux-x64"));
        await Assert.ThrowsAsync<UpdateException>(() => package.ExtractAsync("linux-x64", Path.Combine(_dir, "nema")));
        Assert.False(File.Exists(Path.Combine(_dir, "nema")));
    }

    [Theory]
    [InlineData("popis")]
    [InlineData("potpis")]
    [InlineData("tuđi ključ")]
    [InlineData("skraćen")]
    [InlineData("skraćen popis")]
    [InlineData("produljen")]
    [InlineData("smeće")]
    [InlineData("prazan")]
    public void OdbijaNeispravanPaket(string fault)
    {
        var path = Pack(Path.Combine(_dir, "p"), New);
        UpdatePackage.Open(path, Public(_key));
        var bytes = File.ReadAllBytes(path);
        var manifest = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        switch (fault)
        {
            // Veća verzija u inače ispravnom popisu: samo potpis to može otkriti.
            case "popis": bytes[bytes.AsSpan().IndexOf("1.1.0"u8)] = (byte)'9'; break;
            case "potpis": bytes[12 + manifest + 4 + 20] ^= 1; break;
            case "skraćen": bytes = bytes[..^1]; break;
            case "skraćen popis": bytes = bytes[..40]; break;
            case "produljen": bytes = [.. bytes, 0]; break;
            case "smeće": bytes = RandomNumberGenerator.GetBytes(4000); break;
            case "prazan": bytes = []; break;
        }
        File.WriteAllBytes(path, bytes);
        Assert.Throws<UpdateException>(() => UpdatePackage.Open(path, Public(fault == "tuđi ključ" ? other : _key)));
    }

    [Fact]
    public async Task PromijenjenoIzdanjeNeOstaviDatoteku()
    {
        var path = Pack(Path.Combine(_dir, "p"), New);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1; // zadnje izdanje
        File.WriteAllBytes(path, bytes);
        var package = UpdatePackage.Open(path, Public(_key));
        var target = Path.Combine(_dir, "iz");
        await Assert.ThrowsAsync<UpdateException>(() => package.ExtractAsync(Rids[^1], target));
        Assert.False(File.Exists(target));
        await package.ExtractAsync(Rids[0], target); // ostala su netaknuta
        Assert.Equal(Payload(Rids[0], New), File.ReadAllBytes(target));
    }

    // ---------- Paket uz program ----------

    [Fact]
    public async Task NudiPaketUzProgram()
    {
        Pack(InstalledPackage("a"), New);
        var a = await StartAsync("a");
        Assert.Equal(new AvailableUpdate(New, UpdateSource.Here), a.Update);
        await SameReleaseAsync(await a.GetUpdateAsync(a.Update!, _ => { }), New);
    }

    [Theory]
    [InlineData("1.1.0")]
    [InlineData("1.1.0.0")] // tako verziju čita pokrenuti program
    [InlineData("1.2.0")]
    public async Task NeNudiIstuNiStarijuVerziju(string running)
    {
        Pack(InstalledPackage("a"), New);
        Assert.Null((await StartAsync("a", Version.Parse(running))).Update);
    }

    [Fact]
    public async Task PaketSePojaviTekKadJeCijelANestaneKadSeObriše()
    {
        var a = await StartAsync("a");
        Assert.Null(a.Update);
        var bytes = File.ReadAllBytes(Pack(Path.Combine(_dir, "p"), New));
        File.WriteAllBytes(InstalledPackage("a"), bytes[..^1000]);
        await Task.Delay(11_000); // barem jedan krug provjera
        Assert.Null(a.Update);
        using (var f = new FileStream(InstalledPackage("a"), FileMode.Append)) f.Write(bytes.AsSpan(^1000));
        await WaitAsync(() => a.Update == new AvailableUpdate(New, UpdateSource.Here));
        File.Delete(InstalledPackage("a"));
        await WaitAsync(() => a.Update is null);
    }

    // ---------- Paket s drugog računala ----------

    [Fact]
    public async Task PreuzimaOdUparenogINudiDalje()
    {
        LocalShareNode a = await StartAsync("a"), b = await StartAsync("b");
        await PairAsync(a, b);
        Assert.Null(a.Update);
        Pack(InstalledPackage("b"), New); // stiže dok oba već rade
        await WaitAsync(() => a.Update is not null);
        Assert.Equal(new AvailableUpdate(New, UpdateSource.Peer, b.Id, "b"), a.Update);

        var progress = new ConcurrentQueue<double>();
        var package = await a.GetUpdateAsync(a.Update!, progress.Enqueue);
        Assert.Equal(1, progress.Last());
        await SameReleaseAsync(package, New);
        Assert.Equal([Path.Combine(a.UpdateDir, UpdatePackage.FileName)], Directory.GetFileSystemEntries(a.UpdateDir));
        Assert.Equal(new AvailableUpdate(New, UpdateSource.Here), a.Update);

        // Treće računalo, upareno samo s A, dobiva isti paket od njega.
        var c = await StartAsync("c");
        await PairAsync(c, a);
        await WaitAsync(() => c.Update is not null);
        Assert.Equal(a.Id, c.Update!.PeerId);
        await SameReleaseAsync(await c.GetUpdateAsync(c.Update, _ => { }), New);
    }

    [Fact]
    public async Task NoviPaketZamjenjujeStarogDokGaNetkoČita()
    {
        Pack(InstalledPackage("a"), New);
        var a = await StartAsync("a");
        using (UpdatePackage.OpenRead(InstalledPackage("a"))) Pack(InstalledPackage("a"), new Version(1, 2, 0));
        await WaitAsync(() => a.Update?.Version == new Version(1, 2, 0));
    }

    [Fact]
    public async Task NeupareniNeNudiINeDobivaPaket()
    {
        Pack(InstalledPackage("b"), New);
        LocalShareNode a = await StartAsync("a"), b = await StartAsync("b");
        var peer = await a.AddManualAsync($"127.0.0.1:{b.Port}");
        Assert.Equal(PeerStatus.Online, peer.Status);
        Assert.Null(a.Update);

        using var raw = RawClient("a", b);
        var target = Path.Combine(_dir, "ukradeno");
        var e = await Assert.ThrowsAsync<PeerException>(() => raw.DownloadAsync("/api/update", target, 1 << 20, _ => { }, _ => { }, default));
        Assert.Equal(ErrorCodes.NotPaired, e.Code);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task OdbijaPaketPotpisanTuđimKljučem()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Pack(InstalledPackage("b"), New, other);
        LocalShareNode a = await StartAsync("a"), b = await StartAsync("b", key: other);
        await PairAsync(a, b);
        await WaitAsync(() => a.Update is not null);
        var e = await Assert.ThrowsAsync<UpdateException>(() => a.GetUpdateAsync(a.Update!, _ => { }));
        Assert.Contains("potpis", e.Message);
        NothingLeft(a);
        Assert.Equal(b.Id, a.Update!.PeerId); // nije postao naš
    }

    [Fact]
    public async Task OdbijaStarijuVerzijuOdNajavljene()
    {
        Pack(InstalledPackage("b"), New);
        LocalShareNode a = await StartAsync("a"), b = await StartAsync("b");
        await PairAsync(a, b);
        await WaitAsync(() => a.Update is not null);
        // Najava 9.0.0, a B poslužuje ispravno potpisan 1.1.0.
        var e = await Assert.ThrowsAsync<UpdateException>(() => a.GetUpdateAsync(new AvailableUpdate(new Version(9, 0, 0), UpdateSource.Peer, b.Id, "b"), _ => { }));
        Assert.Contains("starija", e.Message);
        NothingLeft(a);
        // Neuspjeh ne smije zaključati sljedeći pokušaj.
        await SameReleaseAsync(await a.GetUpdateAsync(a.Update!, _ => { }), New);
    }

    // ---------- GitHub ----------

    /// <summary>Ponaša se kao GitHub: /latest preusmjerava na oznaku, a preuzimanje na drugu adresu.</summary>
    private sealed class FakeGitHub(string folder) : IAsyncDisposable
    {
        private WebApplication _app = null!;
        public string? Latest, MovedTo;
        public int Downloads;
        public string Url { get; private set; } = "";

        public async Task<FakeGitHub> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.Urls.Add("http://127.0.0.1:0");
            _app.MapGet("/r/releases/latest", () => MovedTo is not null ? Results.Redirect(MovedTo) : Latest is null ? Results.NotFound() : Results.Redirect($"{Url}/releases/tag/{Latest}"));
            _app.MapGet("/novi/releases/latest", () => Results.Redirect("/novi/releases/tag/" + Latest));
            _app.MapGet("/r/releases/download/{tag}/{file}", (string tag, string file) => Results.Redirect($"/datoteke/{tag}/{file}"));
            _app.MapGet("/datoteke/{tag}/{file}", (string tag, string file) =>
            {
                Interlocked.Increment(ref Downloads);
                return File.Exists(Path.Combine(folder, tag, file)) ? Results.File(Path.Combine(folder, tag, file)) : Results.NotFound();
            });
            await _app.StartAsync();
            Url = _app.Urls.First() + "/r";
            return this;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [Fact]
    public async Task PreuzimaSGitHubaIDijeliUKući()
    {
        var folder = Path.Combine(_dir, "github");
        await using var github = await new FakeGitHub(folder).StartAsync();
        LocalShareNode a = await StartAsync("a", releases: github.Url), b = await StartAsync("b");
        await a.CheckOnlineAsync();
        Assert.Null(a.Update); // još nema nijednog izdanja

        github.Latest = "v1.0.0";
        await a.CheckOnlineAsync();
        Assert.Null(a.Update);

        github.Latest = "v1.1.0";
        await a.CheckOnlineAsync();
        Assert.Equal(new AvailableUpdate(New, UpdateSource.GitHub), a.Update);
        var e = await Assert.ThrowsAsync<UpdateException>(() => a.GetUpdateAsync(a.Update!, _ => { }));
        Assert.Contains("404", e.Message);
        NothingLeft(a);

        a.Settings.CheckOnline = false; // sam ne traži, ali ono što je korisnik zatražio i dalje nudi
        Assert.NotNull(a.Update);
        a.Settings.CheckOnline = true;

        Pack(Path.Combine(folder, "v1.1.0", UpdatePackage.FileName), New);
        await SameReleaseAsync(await a.GetUpdateAsync(a.Update!, _ => { }), New);
        Assert.Equal(UpdateSource.Here, a.Update!.Source);
        Assert.Equal(2, github.Downloads);

        // B isto izdanje uzima od A, a ne s interneta.
        await PairAsync(b, a);
        await WaitAsync(() => b.Update?.Source == UpdateSource.Peer);
        await SameReleaseAsync(await b.GetUpdateAsync(b.Update!, _ => { }), New);
        Assert.Equal(2, github.Downloads);
    }

    [Theory]
    [InlineData("v0.5")]
    [InlineData("v99.0")]
    [InlineData("v9.9.9.9")]
    [InlineData("v9.9.-1")]
    [InlineData("v9.9.9-beta")]
    [InlineData("zadnja")]
    public async Task ZanemarujeOznakuKojaNijeVerzija(string tag)
    {
        await using var github = await new FakeGitHub(_dir).StartAsync();
        github.Latest = tag;
        var a = await StartAsync("a", releases: github.Url);
        await a.CheckOnlineAsync();
        Assert.Null(a.Update);
        Assert.Null(UpdatePackage.ParseVersion(tag.TrimStart('v'))); // isto pravilo vrijedi i za ponudu drugog računala
    }

    [Fact]
    public async Task PratiPreseljeniRepozitorijIPoštujeIsključenuProvjeru()
    {
        await using var github = await new FakeGitHub(_dir).StartAsync();
        github.MovedTo = "/novi/releases/latest";
        github.Latest = "v1.1.0";
        Directory.CreateDirectory(Path.Combine(_dir, "a", "podaci"));
        new SettingsStore(Path.Combine(_dir, "a", "podaci")).CheckOnline = false;
        var a = await StartAsync("a", releases: github.Url);
        await Task.Delay(1500);
        Assert.Null(a.Update);
        await a.CheckOnlineAsync();
        Assert.Equal(new AvailableUpdate(New, UpdateSource.GitHub), a.Update);
    }

    [Fact]
    public async Task MapaSProgramomSeNeSinkronizira()
    {
        var a = await StartAsync("a");
        Assert.Contains("program", a.CheckSyncFolder(InstallDir("a")));
        Assert.Contains("program", a.CheckSyncFolder(Path.Combine(_dir, "a")));
        Assert.Null(a.CheckSyncFolder(Path.Combine(InstallDir("a"), "podmapa")));
    }

    [Fact]
    public async Task SGitHubaNePrihvaćaTuđeNiStarijeIzdanje()
    {
        var folder = Path.Combine(_dir, "github");
        await using var github = await new FakeGitHub(folder).StartAsync();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        github.Latest = "v1.1.0";
        var a = await StartAsync("a", releases: github.Url);
        await WaitAsync(() => a.Update is not null); // provjerava sam, bez klika
        Pack(Path.Combine(folder, "v1.1.0", UpdatePackage.FileName), New, other);
        Assert.Contains("potpis", (await Assert.ThrowsAsync<UpdateException>(() => a.GetUpdateAsync(a.Update!, _ => { }))).Message);
        NothingLeft(a);
        Pack(Path.Combine(folder, "v1.1.0", UpdatePackage.FileName), Old);
        Assert.Contains("starija", (await Assert.ThrowsAsync<UpdateException>(() => a.GetUpdateAsync(a.Update!, _ => { }))).Message);
        NothingLeft(a);
    }

    [Fact]
    public async Task BezInternetaSveDrugoRadi()
    {
        var a = await StartAsync("a", releases: "http://127.0.0.1:9");
        Assert.Contains("GitHub", (await Assert.ThrowsAsync<UpdateException>(() => a.CheckOnlineAsync())).Message);
        Assert.Null(a.Update);
        Pack(InstalledPackage("a"), New);
        await WaitAsync(() => a.Update?.Source == UpdateSource.Here);
    }

    [Fact]
    public async Task PreuzimaIKrozObrnutuVezu()
    {
        Pack(InstalledPackage("pc"), New);
        LocalShareNode mac = await StartAsync("mac", blocked: () => true), pc = await StartAsync("pc");
        await pc.AddManualAsync($"127.0.0.1:{mac.Port}");
        await WaitAsync(() => mac.Peers.Any(p => p.Id == pc.Id && p is { Status: PeerStatus.Online, Linked: true }));
        Assert.Equal(PairingOutcome.Paired, await mac.PairAsync(pc.Id));
        await WaitAsync(() => mac.Update is not null);
        Assert.Equal(pc.Id, mac.Update!.PeerId);
        await SameReleaseAsync(await mac.GetUpdateAsync(mac.Update, _ => { }), New);
        Assert.True(mac.Peers.Single(p => p.Id == pc.Id).Linked);
        Assert.Null(mac.Update!.PeerId);
    }
}
