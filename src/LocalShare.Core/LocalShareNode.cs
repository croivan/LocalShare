using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LocalShare.Core;

public sealed record NodeOptions
{
    public required string DataDir { get; init; }
    public string? DefaultReceiveFolder { get; init; }
    public int PreferredPort { get; init; } = LocalShareNode.DefaultPort;
    /// <summary>Samo za testove: slušaj samo na ovom računalu i ne koristi mDNS.</summary>
    public bool LoopbackOnly { get; init; }
    /// <summary>Samo za testove: ponašaj se kao da sustav ne dopušta odlazne veze.</summary>
    internal Func<bool>? OutgoingBlocked { get; init; }
    /// <summary>Mapa u kojoj je instaliran program; paket nadogradnje smije stajati uz njega. Null: ne gledaj.</summary>
    public string? InstallDir { get; init; }
    /// <summary>Samo za testove: druga verzija i drugi ključ izdavača.</summary>
    internal Version? Version { get; init; }
    internal string? UpdateKey { get; init; }
    /// <summary>GitHub repozitorij s izdanjima, npr. https://github.com/netko/nesto. Null: ne traži nove verzije na internetu.</summary>
    public string? Releases { get; init; }
}

/// <summary>Cijela logika aplikacije bez sučelja: pronalaženje, uparivanje, slanje i primanje.</summary>
public sealed partial class LocalShareNode : IAsyncDisposable
{
    public const int DefaultPort = 45870;

    private static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ShortCall = TimeSpan.FromSeconds(10);
    private const long IdleLimitMs = 120_000;

    private readonly NodeOptions _options;
    private readonly DeviceIdentity _me;
    private readonly PeerDirectory _directory;
    private readonly Links _links;
    private readonly ConcurrentDictionary<string, ReceiveSession> _receiving = [];
    private readonly CancellationTokenSource _stop = new();
    private Discovery? _discovery;
    private Task _loop = Task.CompletedTask;
    private Task _scan = Task.CompletedTask;
    private long _lastScan = long.MinValue / 2;

    public LocalShareNode(NodeOptions options)
    {
        _options = options;
        Directory.CreateDirectory(options.DataDir);
        Settings = new SettingsStore(options.DataDir, options.DefaultReceiveFolder);
        Activity = new ActivityLog(options.DataDir);
        var version = options.Version ?? typeof(LocalShareNode).Assembly.GetName().Version!;
        Version = new Version(version.Major, version.Minor, version.Build);
        if (options.Releases is { } releases) _releases = new OnlineReleases(releases);
        _me = DeviceIdentity.LoadOrCreate(options.DataDir);
        _links = new Links((address, port, id, name) => Dial(address, port, id, name), () => Port, _stop.Token);
        _directory = new PeerDirectory(_me, Settings, Hello, Connect, _links);
        _links.Arrived += id => { if (_directory.Find(id)?.Status != PeerStatus.Online) _ = _directory.ProbeAsync(id); };
        _directory.Changed += () => PeersChanged?.Invoke();
    }

    public SettingsStore Settings { get; }
    public ActivityLog Activity { get; }
    public string Id => _me.Id;
    public int Port { get; private set; }
    public IReadOnlyList<Peer> Peers => _directory.Snapshot();

    /// <summary>Zašto automatsko pronalaženje ne radi, ili null ako radi.</summary>
    public string? DiscoveryError { get; private set; }

    /// <summary>macOS nije dopustio pristup lokalnoj mreži, pa ne možemo ni tražiti ni slati.</summary>
    public bool LocalNetworkBlocked { get; private set; }

    // Događaji stižu s pozadinskih dretvi.
    public event Action? PeersChanged;
    public event Action<PairingSession>? PairingStarted;
    public event Action<IncomingOffer>? OfferReceived;
    public event Action<Transfer>? TransferAdded;

    private void Announce(Transfer transfer)
    {
        transfer.Finished = Activity.Add;
        TransferAdded?.Invoke(transfer);
    }

    private HelloDto Hello() => new(Settings.DeviceName, Port, Offer: BestPackage?.Version.ToString(3));

    private PeerClient Dial(string address, int port, string? id, string name) =>
        new(_me, address, port, id, name, _options.OutgoingBlocked?.Invoke() == true ? _ => throw new SocketException((int)SocketError.HostUnreachable) : null);

    /// <summary>Veza prema poznatom računalu: izravna ili, ako to ne ide, kroz vezu koju nam je ono otvorilo.</summary>
    private PeerClient Connect(Peer peer) => peer.Linked
        ? new PeerClient(_me, peer.Address, peer.Port, peer.Id, peer.Name, ct => _links.TakeAsync(peer.Id, ct))
        : Dial(peer.Address, peer.Port, peer.Id, peer.Name);

    public async Task StartAsync()
    {
        await StartServerAsync();
        ReceiveSession.RemoveLeftovers(Settings.ReceiveFolder);
        StartSyncs();
        FindPackages();
        if (!_options.LoopbackOnly) StartDiscovery();
        _loop = Task.Run(LoopAsync);
    }

    private void StartDiscovery()
    {
        var discovery = new Discovery();
        try
        {
            discovery.Announced += _directory.OnAnnounced;
            discovery.Start(Id, Settings.DeviceName, Port, LocalAddresses());
            _discovery = discovery;
            DiscoveryError = null;
        }
        catch (Exception e) when (e is SocketException or InvalidOperationException or AggregateException)
        {
            discovery.Dispose();
            DiscoveryError = e.Message;
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        for (var tick = 0; ; tick++)
        {
            try
            {
                if (tick % 2 == 0)
                {
                    FindPackages();
                    CheckOnlineIfDue();
                    _discovery?.Query();
                    await _directory.RefreshAsync();
                    StartScanIfDue();
                }
                foreach (var s in _syncs.Values) s.ReleaseStaleLease();
                foreach (var (id, s) in _receiving)
                {
                    if (s.Transfer.State == TransferState.Running && s.Transfer.IdleMs > IdleLimitMs)
                    {
                        s.Transfer.Fail($"Veza s računalom {s.Transfer.PeerName} je prekinuta.");
                        s.Cleanup();
                    }
                    else if (!s.Transfer.IsActive && s.Transfer.IdleMs > IdleLimitMs)
                    {
                        s.Cleanup();
                        _receiving.TryRemove(id, out _);
                    }
                }
                await timer.WaitForNextTickAsync(_stop.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* postavke se trenutačno ne mogu spremiti */ }
        }
    }

    /// <summary>Dok nikoga ne vidimo, mrežu pretražujemo svakih 30 s, a inače svakih 5 min.</summary>
    private void StartScanIfDue()
    {
        if (_options.LoopbackOnly || !_scan.IsCompleted) return;
        var pause = Peers.Any(p => p.Status == PeerStatus.Online) ? 300_000 : 30_000;
        if (Environment.TickCount64 - _lastScan < pause) return;
        _lastScan = Environment.TickCount64;
        _scan = ScanAsync();
    }

    private async Task ScanAsync()
    {
        try
        {
            LocalNetworkBlocked = await LanScanner.IsBlockedByMacAsync(_stop.Token);
            if (LocalNetworkBlocked) return;
            var known = Peers.Where(p => p.Status == PeerStatus.Online).Select(p => p.Address).ToHashSet();
            var targets = LanScanner.LocalNeighbours().Where(ip => !known.Contains(ip.ToString()));
            foreach (var ip in await LanScanner.FindOpenAsync(targets, DefaultPort, _stop.Token))
            {
                try
                {
                    using var client = Dial(ip.ToString(), DefaultPort, null, ip.ToString());
                    var reply = await client.PostAsync<HelloDto>("/api/hello", Hello(), _stop.Token, ShortCall);
                    _directory.OnHello(client.RemoteId!, Names.Clean(reply.Name, ip.ToString()), ip.ToString(), DefaultPort);
                }
                catch (PeerException) { } // na tom priključku je neki drugi program
            }
        }
        catch (Exception e) when (e is OperationCanceledException or NetworkInformationException) { }
    }

    /// <summary>Adrese ovog računala u kućnoj mreži (sučelja koja imaju izlaz prema usmjerivaču).</summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties())
            .Select(p => (HasGateway: p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)),
                Addresses: p.UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork)))
            .ToList();
        var routed = all.Where(x => x.HasGateway).SelectMany(x => x.Addresses).ToList();
        return routed.Count > 0 ? routed : [.. all.SelectMany(x => x.Addresses)];
    }

    /// <summary>Ručno dodavanje: "192.168.1.20" ili "192.168.1.20:45870".</summary>
    public async Task<Peer> AddManualAsync(string text, CancellationToken ct = default)
    {
        text = text.Trim();
        var port = DefaultPort;
        var colon = text.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(text[(colon + 1)..], out port) || port is < 1 or > 65535) throw new PeerException("Broj priključka (iza dvotočke) nije ispravan.");
            text = text[..colon];
        }
        // "192.168.1" bi se inače protumačio kao 192.168.0.1.
        if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || text.Count(c => c == '.') != 3)
            throw new PeerException("Upiši IP adresu, na primjer 192.168.1.20.");

        using var client = Dial(ip.ToString(), port, null, text);
        var reply = await client.PostAsync<HelloDto>("/api/hello", Hello(), ct, ShortCall);
        var id = client.RemoteId!;
        if (id == Id) throw new PeerException("To je adresa ovog računala.");
        _directory.OnHello(id, Names.Clean(reply.Name, text), ip.ToString(), port);
        // Provjera je možda već u tijeku na drugoj dretvi; pričekaj njezin ishod.
        await _directory.ProbeAsync(id);
        for (var i = 0; i < 50 && _directory.Find(id)?.Status == PeerStatus.Checking; i++) await Task.Delay(100, ct);
        return _directory.Find(id) ?? throw new PeerException($"{text} ne odgovara.");
    }

    // ---------- Uparivanje (strana koja pokreće) ----------

    private readonly Lock _pairLock = new();
    private PendingPair? _pending;

    private sealed class PendingPair
    {
        public required string Session, PeerId, PeerName;
        public byte[] Commitment = [], Nonce = [];
        public PairingSession? Ui;
        public long Started = Environment.TickCount64;

        public bool Expired
        {
            get
            {
                if (Ui?.Completion.IsCompleted == true) return true;
                // Odbili smo, pa ne čekamo da i druga strana klikne.
                if (Ui is { Incoming: true, Decision: { IsCompletedSuccessfully: true, Result: false } }) return true;
                var age = Environment.TickCount64 - Started;
                return Ui is null ? age > 10_000 : age > PairingTimeout.TotalMilliseconds + 10_000;
            }
        }
    }

    private bool TryBeginPairing(PendingPair pair)
    {
        lock (_pairLock)
        {
            if (_pending is { Expired: false }) return false;
            _pending = pair;
            return true;
        }
    }

    private void EndPairing(PendingPair pair)
    {
        lock (_pairLock) if (_pending == pair) _pending = null;
    }

    public async Task<PairingOutcome> PairAsync(string peerId)
    {
        var peer = _directory.Find(peerId) ?? throw new PeerException("To računalo više nije na mreži.");
        var pair = new PendingPair { Session = "", PeerId = peerId, PeerName = peer.Name };
        if (!TryBeginPairing(pair)) throw new PeerException("Jedno uparivanje je već u tijeku.");
        try
        {
            using var client = Connect(peer);
            var nonce = RandomNumberGenerator.GetBytes(PairingCode.NonceSize);
            var start = await client.PostAsync<PairStartReply>("/api/pair/start",
                new PairStartDto(PairingCode.Commit(nonce), Settings.DeviceName), _stop.Token, ShortCall);
            if (start.Nonce is not { Length: PairingCode.NonceSize }) throw new PeerException($"{peer.Name} je poslalo neispravan odgovor.");
            var session = new PairSessionDto(start.Session);
            await client.PostAsync("/api/pair/reveal", new PairRevealDto(start.Session, nonce), _stop.Token, ShortCall);

            var ui = pair.Ui = new PairingSession(peerId, peer.Name, PairingCode.Compute(Id, peerId, nonce, start.Nonce), incoming: false);
            PairingStarted?.Invoke(ui);

            bool confirmed;
            try { confirmed = await ui.Decision.WaitAsync(PairingTimeout, _stop.Token); }
            catch (TimeoutException) { confirmed = false; }

            if (!confirmed)
            {
                try { await client.PostAsync("/api/pair/cancel", session, _stop.Token, ShortCall); }
                catch (PeerException) { }
                ui.Complete(PairingOutcome.Rejected);
                return PairingOutcome.Rejected;
            }

            try
            {
                var reply = await client.PostAsync<PairConfirmReply>("/api/pair/confirm", session, _stop.Token, PairingTimeout + ShortCall);
                if (reply.Accepted)
                {
                    Settings.Trust(peerId, peer.Name);
                    Settings.Update(peerId, d => d with { LastAddress = peer.Address, LastPort = peer.Port });
                    PeersChanged?.Invoke();
                }
                var outcome = reply.Accepted ? PairingOutcome.Paired : PairingOutcome.Rejected;
                ui.Complete(outcome);
                return outcome;
            }
            catch (PeerException e)
            {
                ui.Complete(PairingOutcome.Failed, e.Message);
                throw;
            }
        }
        finally
        {
            pair.Ui?.Complete(PairingOutcome.Failed);
            EndPairing(pair);
        }
    }

    public void Forget(string peerId)
    {
        foreach (var s in Settings.Syncs.Where(s => s.PeerId == peerId)) _ = RemoveSyncAsync(s.Id);
        Settings.Forget(peerId);
        foreach (var s in _receiving.Values.Where(s => s.Transfer.PeerId == peerId)) s.Transfer.Cancel();
        PeersChanged?.Invoke();
    }

    // ---------- Slanje ----------

    public Transfer Send(string peerId, IReadOnlyList<string> paths)
    {
        var name = Settings.Find(peerId)?.Name ?? "Računalo";
        var first = Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]));
        var transfer = new Transfer(peerId, name, incoming: false, first.Length > 0 ? first : paths[0]);
        Announce(transfer);
        _ = Task.Run(() => SendAsync(transfer, paths));
        return transfer;
    }

    private async Task SendAsync(Transfer transfer, IReadOnlyList<string> paths)
    {
        var ct = transfer.Token;
        string? remote = null;
        PeerClient? client = null;
        try
        {
            var manifest = SendManifest.Build(paths, ct);
            foreach (var s in manifest.Skipped) transfer.AddProblem(s);
            var offer = manifest.Offer;
            if (offer.Files.Count + offer.Folders.Count == 0) throw new PeerException("Nema ničega što se može poslati.");
            if (offer.Files.Count + offer.Folders.Count > 200_000) throw new PeerException("Previše datoteka odjednom (najviše 200.000). Pošalji ih u više dijelova ili kao ZIP.");
            transfer.Title = TransferTitle.For(offer);
            transfer.TotalFiles = offer.Files.Count;
            transfer.TotalBytes = offer.Files.Sum(f => f.Size);

            var peer = _directory.Find(transfer.PeerId) ?? throw new PeerException($"{transfer.PeerName} nije na mreži.");
            client = Connect(peer);
            if (!transfer.Advance(TransferState.Waiting)) return;
            var reply = await client.PostAsync<OfferReply>("/api/transfer/offer", offer, ct, OfferTimeout + ShortCall);
            remote = reply.Transfer;
            if (!transfer.Advance(TransferState.Running)) throw new OperationCanceledException();

            for (var i = 0; i < offer.Files.Count; i++)
                await SendFileAsync(client, transfer, remote, i, offer.Files[i], manifest.Sources[i], ct);

            await client.PostAsync($"/api/transfer/{remote}/finish", new { }, ct, TimeSpan.FromSeconds(30));
            if (transfer.DoneFiles == 0 && transfer.TotalFiles > 0) transfer.Finish(TransferState.Failed, "Nijedna datoteka nije poslana.");
            else transfer.Finish(TransferState.Completed);
        }
        catch (OperationCanceledException)
        {
            transfer.Finish(TransferState.Cancelled);
            if (remote is not null) await TellCancelledAsync(client!, remote);
        }
        catch (PeerException e)
        {
            if (e.Code == ErrorCodes.NotPaired)
            {
                Settings.Forget(transfer.PeerId);
                PeersChanged?.Invoke();
            }
            transfer.Finish(TransferState.Failed, await ExplainAsync(client, transfer, remote, e));
        }
        catch (Exception e)
        {
            transfer.Finish(TransferState.Failed, "Neočekivana greška: " + e.Message);
            if (remote is not null) await TellCancelledAsync(client!, remote);
        }
        finally
        {
            client?.Dispose();
        }
    }

    private static async Task SendFileAsync(PeerClient client, Transfer transfer, string remote, int index, FileEntry entry, string source, CancellationToken ct)
    {
        FileStream file;
        try
        {
            file = new FileStream(source, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        }
        catch (FileNotFoundException) { transfer.AddProblem($"{entry.Path}: datoteka više ne postoji"); return; }
        catch (UnauthorizedAccessException) { transfer.AddProblem($"{entry.Path}: nema dozvole za čitanje"); return; }
        catch (IOException) { transfer.AddProblem($"{entry.Path}: datoteku koristi drugi program"); return; }

        await using (file)
        {
            if (file.Length != entry.Size) { transfer.AddProblem($"{entry.Path}: promijenila se tijekom slanja"); return; }
            var content = new FileUploadContent(file, entry.Size, transfer.AddBytes);
            try
            {
                await client.PutAsync($"/api/transfer/{remote}/files/{index}", content, ct);
                transfer.FileDone();
            }
            catch (Exception e) when (content.ReadError is not null && e is PeerException or IOException)
            {
                transfer.AddProblem($"{entry.Path}: greška pri čitanju s diska");
            }
            catch (PeerException e) when (e.Code == ErrorCodes.BadChecksum)
            {
                transfer.AddProblem($"{entry.Path}: kontrolni zbroj se ne slaže, pošalji ponovno");
            }
        }
    }

    /// <summary>Kad drugo računalo prekine usred datoteke, mi vidimo samo puknutu vezu. Zato pitamo što se dogodilo.</summary>
    private static async Task<string> ExplainAsync(PeerClient? client, Transfer transfer, string? remote, PeerException e)
    {
        if (client is null || remote is null || e.Code is not null) return e.Message;
        var state = await client.TryGetAsync<TransferStateDto>($"/api/transfer/{remote}/state", TimeSpan.FromSeconds(5));
        return state?.State == nameof(TransferState.Cancelled) ? ErrorCodes.Describe(ErrorCodes.Cancelled, transfer.PeerName) : e.Message;
    }

    private static async Task TellCancelledAsync(PeerClient client, string remote)
    {
        try { await client.PostAsync($"/api/transfer/{remote}/cancel", new { }, CancellationToken.None, TimeSpan.FromSeconds(5)); }
        catch (PeerException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var s in _receiving.Values)
        {
            s.Transfer.Cancel();
            s.Cleanup();
        }
        await StopSyncsAsync();
        _discovery?.Dispose();
        await _loop;
        await _scan;
        await _onlineCheck;
        _releases?.Dispose();
        await StopServerAsync();
        _me.Dispose();
    }
}
