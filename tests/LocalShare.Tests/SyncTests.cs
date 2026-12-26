using System.Diagnostics;
using LocalShare.Core;

namespace LocalShare.Tests;

/// <summary>Dva uparena čvora i prave mape na disku.</summary>
public sealed class SyncTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "localshare-sync-" + Guid.NewGuid().ToString("N"));
    private LocalShareNode _a = null!, _b = null!;
    private string A => Path.Combine(_dir, "A", "Projekti");
    private string B => Path.Combine(_dir, "B", "Projekti");
    private string Id => _a.Settings.Syncs[0].Id;

    private async Task<LocalShareNode> StartAsync(string name)
    {
        var node = new LocalShareNode(new NodeOptions { DataDir = Path.Combine(_dir, name + "-podaci"), DefaultReceiveFolder = Path.Combine(_dir, name + "-in"), PreferredPort = 0, LoopbackOnly = true });
        node.Settings.DeviceName = name == "a" ? "Ured" : "Mac";
        await node.StartAsync();
        return node;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(A);
        Directory.CreateDirectory(B);
        _a = await StartAsync("a");
        _b = await StartAsync("b");
        await _a.AddManualAsync($"127.0.0.1:{_b.Port}");
        _a.PairingStarted += s => s.Confirm();
        _b.PairingStarted += s => s.Confirm();
        Assert.Equal(PairingOutcome.Paired, await _a.PairAsync(_b.Id));
        await WaitAsync(() => _b.Peers.Any(p => p.Id == _a.Id && p.Status == PeerStatus.Online));
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task SetUpAsync(SyncDirection fromA, bool deletes = false)
    {
        void Accept(SyncInvite i) { Assert.Equal((SyncFolder.Flip(fromA), "Projekti"), (i.Direction, i.Name)); i.Accept(B); }
        _b.SyncInvited += Accept;
        await _a.CreateSyncAsync(_b.Id, A, fromA, deletes);
        _b.SyncInvited -= Accept;
        await QuietAsync();
    }

    private static void Write(string root, string name, string text)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string? Read(string root, string name)
    {
        try { return File.ReadAllText(Path.Combine(root, name)); }
        catch (IOException) { return null; }
    }

    private static async Task WaitAsync(Func<bool> condition, int seconds = 30)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed.TotalSeconds < seconds) await Task.Delay(50);
        Assert.True(condition(), "Uvjet se nije ispunio na vrijeme.");
    }

    private Task ArrivesAsync(string root, string name, string? text) => WaitAsync(() => Read(root, name) == text);

    /// <summary>Obje strane su mirne i takve ostanu.</summary>
    private async Task QuietAsync()
    {
        bool Calm(LocalShareNode n) => n.SyncStatusOf(Id).State == SyncState.UpToDate;
        for (var calm = 0; calm < 12;)
        {
            await WaitAsync(() => Calm(_a) && Calm(_b));
            await Task.Delay(100);
            calm = Calm(_a) && Calm(_b) ? calm + 1 : 0;
        }
    }

    private static string[] Tree(string root) => [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).Where(p => !p.StartsWith(".slanje-", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    private static string[] InTrash(string root) => Directory.Exists(Path.Combine(root, ".slanje-kos"))
        ? [.. Directory.EnumerateFiles(Path.Combine(root, ".slanje-kos"), "*", SearchOption.AllDirectories).Select(p => Path.GetFileName(p)!).Order()] : [];

    [Fact]
    public async Task ObaSmjera_SpajaPostojećeIPrenosiSvePromjene()
    {
        Write(A, "s-a.txt", "a");
        Write(A, "klijent/logo.txt", "logo");
        Directory.CreateDirectory(Path.Combine(A, "prazna"));
        Write(B, "s-b.txt", "b");
        Write(B, "isto.txt", "isto");
        Write(A, "isto.txt", "isto");
        await SetUpAsync(SyncDirection.Both);
        await ArrivesAsync(B, "klijent/logo.txt", "logo");
        await ArrivesAsync(A, "s-b.txt", "b");
        await QuietAsync();
        Assert.Equal(Tree(A), Tree(B));
        Assert.Equal(["isto.txt", "klijent", "klijent/logo.txt", "prazna", "s-a.txt", "s-b.txt"], Tree(A));

        const UnixFileMode execute = UnixFileMode.UserExecute;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(B, "s-b.txt"), File.GetUnixFileMode(Path.Combine(B, "s-b.txt")) | execute);
        Write(A, "s-b.txt", "promijenio A");
        await ArrivesAsync(B, "s-b.txt", "promijenio A");
        if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(Path.Combine(B, "s-b.txt")).HasFlag(execute)); // izmjena s drugog računala ne oduzima dozvolu za pokretanje
        Write(B, "s-a.txt", "promijenio B");
        await ArrivesAsync(A, "s-a.txt", "promijenio B");
        Assert.Equal(["s-b.txt"], InTrash(B)); // stara verzija je sačuvana

        Directory.Delete(Path.Combine(B, "klijent"), recursive: true);
        await WaitAsync(() => !Directory.Exists(Path.Combine(A, "klijent")));
        Assert.Contains("logo.txt", InTrash(A));
        await QuietAsync();
        Assert.Equal(Tree(A), Tree(B));
        Assert.Equal(["isto.txt", "prazna", "s-a.txt", "s-b.txt"], Tree(A));
        Assert.Empty(_a.SyncNoticesOf(Id));
    }

    [Fact]
    public async Task Sukob_ČuvaObjeVerzijeNaObaRačunala()
    {
        Write(A, "ponuda.txt", "verzija A");
        Write(B, "ponuda.txt", "verzija B");
        await SetUpAsync(SyncDirection.Both);
        await WaitAsync(() => Tree(A).Length == 2 && Tree(B).Length == 2);
        await QuietAsync();
        Assert.Equal(Tree(A), Tree(B));
        foreach (var root in (string[])[A, B])
            Assert.Equal(["verzija A", "verzija B"], Tree(root).Select(f => Read(root, f)).Order());
        Assert.Single(_a.SyncNoticesOf(Id).Concat(_b.SyncNoticesOf(Id)));
    }

    [Fact]
    public async Task SamoŠalje_NištaSeNeVraćaIBrisanjeSeNePrenosi()
    {
        Write(B, "tuđe.txt", "ostaje samo na B");
        Write(A, "slika.txt", "1");
        await SetUpAsync(SyncDirection.Send);
        await ArrivesAsync(B, "slika.txt", "1");
        File.Delete(Path.Combine(A, "slika.txt"));
        Write(A, "druga.txt", "2");
        await ArrivesAsync(B, "druga.txt", "2");
        await QuietAsync();
        Assert.Equal("1", Read(B, "slika.txt"));
        Assert.Equal(["druga.txt"], Tree(A));

        // Ista datoteka ponovno: nova verzija zamijeni staru, bez lažnog sukoba.
        Write(A, "slika.txt", "nova");
        await ArrivesAsync(B, "slika.txt", "nova");
        Assert.Equal(["druga.txt", "slika.txt", "tuđe.txt"], Tree(B));

        // Primatelj je mijenjao svoju kopiju: ne gubi je.
        Write(B, "druga.txt", "bilješke na B");
        await Task.Delay(300);
        Write(A, "druga.txt", "3");
        await ArrivesAsync(B, "druga.txt", "3");
        Assert.Contains(Tree(B), f => Read(B, f) == "bilješke na B");
        await QuietAsync();
        Assert.Equal(["druga.txt", "slika.txt"], Tree(A));
    }

    [Fact]
    public async Task SamoŠalje_SBrisanjem_PremještaUKoš()
    {
        Write(A, "a.txt", "1");
        await SetUpAsync(SyncDirection.Send, deletes: true);
        await ArrivesAsync(B, "a.txt", "1");
        await QuietAsync();
        File.Delete(Path.Combine(A, "a.txt"));
        await ArrivesAsync(B, "a.txt", null);
        Assert.Equal(["a.txt"], InTrash(B));
    }

    [Fact]
    public async Task SamoPrima_DrugaStranaŠalje()
    {
        await SetUpAsync(SyncDirection.Receive);
        Write(B, "s-maca.txt", "x");
        await ArrivesAsync(A, "s-maca.txt", "x");
        Write(A, "lokalno.txt", "y");
        await Task.Delay(4000);
        Assert.Equal(["s-maca.txt"], Tree(B));
    }

    [Fact]
    public async Task NestalaMapaNeBrišeNaDrugomRačunalu()
    {
        Write(A, "važno.txt", "1");
        await SetUpAsync(SyncDirection.Both);
        await ArrivesAsync(B, "važno.txt", "1");
        await QuietAsync();
        await _a.DisposeAsync(); // dok program radi, Windows ne dopušta micanje mape
        Directory.Move(A, A + "-disk");
        _a = await StartAsync("a");
        await WaitAsync(() => _a.SyncStatusOf(Id).State == SyncState.Error);
        Directory.CreateDirectory(A); // prazna mapa na istom mjestu, kao kad se disk ne priključi
        await Task.Delay(17_000); // dulje od ponovnog pokušaja
        Assert.Equal(SyncState.Error, _a.SyncStatusOf(Id).State);
        Assert.Equal("1", Read(B, "važno.txt"));
    }

    [Fact]
    public async Task PromjeneDokJeUgašenoStignuNakonPaljenja_IzmjenaPobjeđujeBrisanje()
    {
        foreach (var f in (string[])["mijenja-se.txt", "briše-se.txt", "sporna.txt"]) Write(A, f, "1");
        await SetUpAsync(SyncDirection.Both);
        await WaitAsync(() => Tree(B).Length == 3);
        await QuietAsync();
        await _a.DisposeAsync();
        Write(A, "mijenja-se.txt", "22");
        Write(A, "nova.txt", "n");
        File.Delete(Path.Combine(A, "briše-se.txt"));
        File.Delete(Path.Combine(A, "sporna.txt"));
        Write(B, "sporna.txt", "izmijenjena na B");
        await WaitAsync(() => _b.SyncStatusOf(_b.Settings.Syncs[0].Id).State is SyncState.Waiting or SyncState.Error);

        _a = await StartAsync("a");
        await ArrivesAsync(B, "mijenja-se.txt", "22");
        await ArrivesAsync(B, "nova.txt", "n");
        await ArrivesAsync(B, "briše-se.txt", null);
        await ArrivesAsync(A, "sporna.txt", "izmijenjena na B");
        await QuietAsync();
        Assert.Equal(Tree(A), Tree(B));
    }

    [Fact]
    public async Task PauzaIPrekid()
    {
        await SetUpAsync(SyncDirection.Both);
        _b.PauseSync(Id, true);
        Write(A, "a.txt", "1");
        await WaitAsync(() => _a.SyncStatusOf(Id).Message?.Contains("pauzirana") == true);
        Assert.Null(Read(B, "a.txt"));
        _b.PauseSync(Id, false);
        _a.PauseSync(Id, true);
        _a.PauseSync(Id, false);
        await ArrivesAsync(B, "a.txt", "1");

        var id = Id;
        await _a.RemoveSyncAsync(id);
        await WaitAsync(() => _b.SyncStatusOf(id).State == SyncState.Ended);
        Assert.Equal("1", Read(A, "a.txt"));
        Assert.Equal("1", Read(B, "a.txt"));
        await _b.RemoveSyncAsync(id);
        Assert.Empty(_b.Settings.Syncs);
    }

    [Fact]
    public async Task OdbijenPozivIPreklapanjeMapa()
    {
        _b.SyncInvited += i => i.Reject();
        Assert.Contains("odbijena", (await Assert.ThrowsAsync<PeerException>(() => _a.CreateSyncAsync(_b.Id, A, SyncDirection.Both, false))).Message);
        Assert.Empty(_a.Settings.Syncs);
        Assert.Empty(_b.Settings.Syncs);
        Assert.NotNull(_a.CheckSyncFolder(Path.GetPathRoot(A)!));
        Assert.NotNull(_a.CheckSyncFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.NotNull(_a.CheckSyncFolder(_dir)); // sadrži postavke programa
        Assert.Null(_a.CheckSyncFolder(A));
    }

    [Fact]
    public async Task PrimateljSamProvjeravaSmjerIPutanje()
    {
        await SetUpAsync(SyncDirection.Send); // B smije samo primati, A samo slati
        Write(A, "a.txt", "1");
        await ArrivesAsync(B, "a.txt", "1");
        await QuietAsync();
        using var asB = new PeerClient(DeviceIdentity.LoadOrCreate(Path.Combine(_dir, "b-podaci")), "127.0.0.1", _a.Port, _a.Id, "A");
        Assert.Equal(ErrorCodes.NotAllowed, (await Assert.ThrowsAsync<PeerException>(() => asB.PostAsync($"/api/sync/{Id}/begin", new { }, default))).Code);

        var junction = Path.Combine(B, "van");
        Directory.CreateDirectory(Path.Combine(_dir, "izvan"));
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{Path.Combine(_dir, "izvan")}\"") { CreateNoWindow = true })!.WaitForExit();
        else Directory.CreateSymbolicLink(junction, Path.Combine(_dir, "izvan"));

        using var asA = new PeerClient(DeviceIdentity.LoadOrCreate(Path.Combine(_dir, "a-podaci")), "127.0.0.1", _b.Port, _b.Id, "B");
        await asA.PostAsync($"/api/sync/{Id}/begin", new { }, default);
        Assert.Equal(ErrorCodes.Busy, (await Assert.ThrowsAsync<PeerException>(() => asA.PostAsync($"/api/sync/{Id}/begin", new { }, default))).Code);
        string[] bad = ["../van.txt", "a/../../van.txt", "/van.txt", ".slanje-mapa", "x/.slanje-kos/y", "a:b.txt", "CON", "kraj.", "van/unutra.txt"];
        var reply = await asA.PostAsync<SyncCheckReply>($"/api/sync/{Id}/check", new SyncCheckDto([.. bad.Select(p => new SyncItemDto(p, 1, new string('0', 64), null, DateTime.UtcNow))]), default);
        Assert.All(reply.Verdicts, v => Assert.Equal(SyncVerdict.BadName, v));
        var put = await Assert.ThrowsAsync<PeerException>(() => asA.PutAsync($"/api/sync/{Id}/file/0", new ByteArrayContent(new byte[33]), default));
        Assert.Equal(SyncVerdict.BadName, put.Code);
        // Brisanje nije dogovoreno, pa ga primatelj ne izvršava ni kad ga netko zatraži.
        var del = await Assert.ThrowsAsync<PeerException>(() => asA.PostAsync<SyncDeleteReply>($"/api/sync/{Id}/delete", new SyncDeleteDto([new SyncItemDto("a.txt", 1, "x", "x", DateTime.UtcNow)]), default));
        Assert.Equal(ErrorCodes.NotAllowed, del.Code);
        await asA.PostAsync($"/api/sync/{Id}/end", new { }, default);
        Assert.Equal("1", Read(B, "a.txt"));
        Directory.Delete(junction);
    }

    [Fact]
    public async Task PunoPromjenaSObjeStraneIstodobnoZavršiJednako()
    {
        await SetUpAsync(SyncDirection.Both);
        await Task.WhenAll(((string Root, string Name)[])[(A, "a"), (B, "b")] is var sides ? sides.Select(s => Task.Run(async () =>
        {
            for (var i = 0; i < 300; i++)
            {
                Write(s.Root, $"{s.Name}{i % 7}/{i}.txt", new string('x', i * 10));
                Write(s.Root, $"zajedno/{i % 40}.txt", $"{s.Name} {i}");
                if (i % 5 == 0) File.Delete(Path.Combine(s.Root, $"{s.Name}{i % 7}", $"{i}.txt"));
                if (i % 50 == 0) await Task.Delay(700);
            }
        })) : []);
        await WaitAsync(() => Tree(A).SequenceEqual(Tree(B)) && Tree(A).Count(f => f.StartsWith("zajedno/", StringComparison.Ordinal)) >= 40, 60);
        await QuietAsync();
        Assert.Equal(Tree(A), Tree(B));
        foreach (var f in Tree(A).Where(f => f.EndsWith(".txt", StringComparison.Ordinal))) Assert.Equal(Read(A, f), Read(B, f));
        Assert.Equal(240, Tree(A).Count(f => f.EndsWith(".txt", StringComparison.Ordinal) && f[0] == 'a'));
    }
}
