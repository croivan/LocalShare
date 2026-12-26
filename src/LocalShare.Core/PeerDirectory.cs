namespace LocalShare.Core;

public enum PeerStatus
{
    /// <summary>Oglasilo se, provjera veze je u tijeku.</summary>
    Checking,
    /// <summary>Veza radi.</summary>
    Online,
    /// <summary>Vidimo oglas, ali se ne možemo spojiti: gotovo uvijek vatrozid na onom računalu.</summary>
    Blocked,
}

public sealed record Peer(string Id, string Name, string Address, int Port, PeerStatus Status, bool Linked = false, Version? Update = null);

/// <summary>Popis računala koja trenutačno vidimo na mreži.</summary>
internal sealed class PeerDirectory(DeviceIdentity me, SettingsStore settings, Func<HelloDto> hello, Func<Peer, PeerClient> connect, Links links)
{
    private sealed class Entry(string id)
    {
        public readonly string Id = id;
        public string Name = "";
        public bool Verified;
        public List<(string Address, int Port)> Candidates = [];
        public PeerStatus Status = PeerStatus.Checking;
        public int Failures;
        public long LastAdvertised = long.MinValue / 2;
        public long LastProbe = long.MinValue / 2;
        public bool Probing;
        public bool DirectFails;
        public bool Linked;
        public Version? Update;
    }

    private const int MaxPeers = 100;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];

    public event Action? Changed;

    public IReadOnlyList<Peer> Snapshot()
    {
        lock (_lock)
            return [.. _entries.Values.Where(e => e.Candidates.Count > 0)
                .Select(e => new Peer(e.Id, e.Name, e.Candidates[0].Address, e.Candidates[0].Port, e.Status, e.Linked, e.Update))];
    }

    public Peer? Find(string id) => Snapshot().FirstOrDefault(p => p.Id == id);

    /// <summary>Ne možemo se sami spojiti na to računalo.</summary>
    public bool NeedsLink(string id) { lock (_lock) return _entries.TryGetValue(id, out var e) && e.DirectFails; }

    public void OnAnnounced(Announcement a)
    {
        if (a.Id == me.Id) return;
        Observe(a.Id, a.Name, a.Address.ToString(), a.Port, verified: false, a.Leaving ? long.MinValue / 2 : Environment.TickCount64);
    }

    /// <summary>Drugo računalo nam se javilo preko TLS-a, pa su mu Id i ime pouzdani.</summary>
    public void OnHello(string id, string name, string address, int port)
    {
        if (id == me.Id || port is <= 0 or > 65535) return;
        Observe(id, name, address, port, verified: true, Environment.TickCount64);
    }

    private void Observe(string id, string name, string address, int port, bool verified, long advertised)
    {
        bool probe;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e))
            {
                if (_entries.Count >= MaxPeers && settings.Find(id) is null) return;
                _entries[id] = e = new Entry(id);
            }
            if (verified || !e.Verified) e.Name = settings.Find(id) is { } t && !verified ? t.Name : name;
            e.Verified |= verified;
            e.LastAdvertised = advertised;
            var known = e.Candidates.Contains((address, port));
            if (!known)
            {
                e.Candidates.Add((address, port));
                if (e.Candidates.Count > 6) e.Candidates.RemoveAt(1);
            }
            probe = !e.Probing && Environment.TickCount64 - e.LastProbe > 2000 && (!known || e.Status != PeerStatus.Online);
        }
        Changed?.Invoke();
        if (probe) _ = ProbeAsync(id);
    }

    /// <summary>Periodična provjera: tko je još tu, a tko je nestao.</summary>
    public async Task RefreshAsync()
    {
        foreach (var d in settings.Devices)
            if (d is { LastAddress: { } address, LastPort: > 0 } && Find(d.Id) is null)
                lock (_lock)
                    if (!_entries.ContainsKey(d.Id))
                        _entries[d.Id] = new Entry(d.Id) { Name = d.Name, Candidates = [(address, d.LastPort)] };

        string[] ids;
        lock (_lock) ids = [.. _entries.Keys];
        await Task.WhenAll(ids.Select(ProbeAsync));
    }

    public async Task ProbeAsync(string id)
    {
        List<(string Address, int Port)> candidates;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e) || e.Probing) return;
            e.Probing = true;
            e.LastProbe = Environment.TickCount64;
            candidates = [.. e.Candidates];
        }

        (string Address, int Port)? found = null;
        HelloDto? reply = null;
        var tries = candidates.Select(c => TryHelloAsync(new Peer(id, "Računalo", c.Address, c.Port, PeerStatus.Checking))).ToList();
        while (tries.Count > 0)
        {
            var done = await Task.WhenAny(tries);
            tries.Remove(done);
            if (await done is not { } r) continue;
            (found, reply) = ((r.Where.Address, r.Where.Port), r.Reply);
            break;
        }
        var direct = found is not null;
        if (found is { } reached) links.Want(id, reached.Address, reached.Port, reply!.NeedsLink);
        else if (links.Has(id) && await TryHelloAsync(new Peer(id, "Računalo", candidates[0].Address, candidates[0].Port, PeerStatus.Checking, Linked: true)) is { } viaLink)
            (found, reply) = (candidates[0], viaLink.Reply);

        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e)) return;
            e.Probing = false;
            e.DirectFails = !direct;
            if (found is not null) e.Linked = !direct;
            if (found is { } where)
            {
                e.Failures = 0;
                e.Status = PeerStatus.Online;
                e.Verified = true;
                e.Update = UpdatePackage.ParseVersion(reply!.Offer);
                e.Name = Names.Clean(reply!.Name, e.Name);
                e.Candidates.Remove(where);
                e.Candidates.Insert(0, where);
                settings.Update(id, d => d with { Name = e.Name, LastAddress = where.Address, LastPort = where.Port });
            }
            else if (++e.Failures >= 2)
            {
                if (Environment.TickCount64 - e.LastAdvertised < 45_000) e.Status = PeerStatus.Blocked;
                else _entries.Remove(id);
            }
        }
        Changed?.Invoke();
    }

    private async Task<(Peer Where, HelloDto Reply)?> TryHelloAsync(Peer where)
    {
        try
        {
            using var client = connect(where);
            return (where, await client.PostAsync<HelloDto>("/api/hello", hello(), CancellationToken.None, TimeSpan.FromSeconds(5)));
        }
        catch (Exception e) when (e is PeerException or IOException or UriFormatException)
        {
            return null;
        }
    }
}
