using Microsoft.AspNetCore.Http;

namespace LocalShare.Core;

public enum UpdateSource { Here, Peer, GitHub }

public sealed record AvailableUpdate(Version Version, UpdateSource Source, string? PeerId = null, string? PeerName = null);

public sealed partial class LocalShareNode
{
    private const long MaxPackage = 2L << 30;
    private static readonly TimeSpan OnlineCheckEvery = TimeSpan.FromHours(6), OnlineRetryAfter = TimeSpan.FromMinutes(10);

    private readonly Lock _updateLock = new();
    private readonly Dictionary<string, (long Size, DateTime Modified)> _seenPackages = [];
    private readonly Dictionary<string, UpdatePackage> _packages = [];
    private readonly OnlineReleases? _releases;
    private Task _onlineCheck = Task.CompletedTask;
    private long _nextOnlineCheck = long.MinValue;
    private volatile Version? _online;
    private volatile bool _askedOnline;
    private int _downloading;

    /// <summary>Radna mapa nadogradnje; preuzeti paket ostaje u njoj da ga i druga računala mogu uzeti od nas.</summary>
    public string UpdateDir => Path.Combine(_options.DataDir, "nadogradnja");
    public Version Version { get; }

    private UpdatePackage? BestPackage { get { lock (_updateLock) return _packages.Values.MaxBy(p => p.Version); } }

    /// <summary>Najnovija verzija do koje možemo doći ili null ako je već imamo. Istu radije uzimamo iz kuće nego s interneta.</summary>
    public AvailableUpdate? Update
    {
        get
        {
            AvailableUpdate? best = null;
            void Offer(AvailableUpdate offered) { if (offered.Version > (best?.Version ?? Version)) best = offered; }

            if (BestPackage is { } own && own.Supports(UpdatePackage.CurrentRid)) Offer(new(own.Version, UpdateSource.Here));
            foreach (var p in Peers)
                if (p is { Status: PeerStatus.Online, Update: { } version } && Settings.Find(p.Id) is not null)
                    Offer(new(version, UpdateSource.Peer, p.Id, p.Name));
            if (_online is { } online && (Settings.CheckOnline || _askedOnline)) Offer(new(online, UpdateSource.GitHub));
            return best;
        }
    }

    /// <summary>Je li se uz program ili u radnoj mapi pojavio (noviji) paket.</summary>
    private void FindPackages()
    {
        string?[] places = [Path.Combine(UpdateDir, UpdatePackage.FileName), _options.InstallDir is { } dir ? Path.Combine(dir, UpdatePackage.FileName) : null];
        var changed = false;
        foreach (var path in places.OfType<string>())
        {
            var info = new FileInfo(path);
            lock (_updateLock)
            {
                if (!info.Exists)
                {
                    _seenPackages.Remove(path);
                    changed |= _packages.Remove(path);
                    continue;
                }
                var now = (info.Length, info.LastWriteTimeUtc);
                if (_seenPackages.TryGetValue(path, out var before) && before == now) continue;
                try
                {
                    _packages.Remove(path);
                    _packages[path] = UpdatePackage.Open(path, _options.UpdateKey);
                    _seenPackages[path] = now;
                }
                catch (UpdateException) { _seenPackages[path] = now; } // nije naš ili još nije cijel; gledamo ponovno kad se promijeni
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // netko ga još zapisuje
                changed = true;
            }
        }
        if (changed) PeersChanged?.Invoke();
    }

    // ---------- GitHub ----------

    private void CheckOnlineIfDue()
    {
        if (_releases is null || !Settings.CheckOnline || !_onlineCheck.IsCompleted || Environment.TickCount64 < _nextOnlineCheck) return;
        _onlineCheck = Quietly();

        async Task Quietly()
        {
            try { await CheckGitHubAsync(_stop.Token); }
            catch (UpdateException) { } // nema interneta; pokušat ćemo ponovno
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>Korisnik je sam zatražio provjeru, pa rezultat vrijedi i kad je automatska isključena.</summary>
    public async Task CheckOnlineAsync(CancellationToken ct = default)
    {
        _askedOnline = true;
        await CheckGitHubAsync(ct);
    }

    private async Task CheckGitHubAsync(CancellationToken ct)
    {
        if (_releases is null) return;
        _nextOnlineCheck = Environment.TickCount64 + (long)OnlineRetryAfter.TotalMilliseconds;
        var latest = await _releases.LatestAsync(ct);
        _nextOnlineCheck = Environment.TickCount64 + (long)OnlineCheckEvery.TotalMilliseconds;
        if (latest == _online) return;
        _online = latest;
        PeersChanged?.Invoke();
    }

    // ---------- Preuzimanje ----------

    /// <summary>Donosi paket na ovo računalo, ako već nije, i vraća ga provjerenog.</summary>
    public async Task<UpdatePackage> GetUpdateAsync(AvailableUpdate update, Action<double> progress, CancellationToken ct = default)
    {
        if (update.Source == UpdateSource.Here) return BestPackage is { } own && own.Version == update.Version ? own : throw new UpdateException("Paket nadogradnje više nije na ovom računalu.");
        if (Interlocked.Exchange(ref _downloading, 1) == 1) throw new UpdateException("Nadogradnja se već preuzima.");
        var part = Path.Combine(UpdateDir, "preuzimanje.part");
        try
        {
            Directory.CreateDirectory(UpdateDir);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            void CheckSpace(long size)
            {
                if (FreeSpace(UpdateDir) is { } free && free < size * 2 + 100_000_000) throw new UpdateException("Na disku nema dovoljno mjesta za nadogradnju.");
            }

            if (update.Source == UpdateSource.GitHub)
            {
                await (_releases ?? throw new UpdateException("Preuzimanje s GitHuba nije uključeno.")).DownloadAsync(update.Version, part, MaxPackage, CheckSpace, progress, linked.Token);
            }
            else
            {
                var peer = _directory.Find(update.PeerId!) ?? throw new UpdateException($"{update.PeerName} više nije na mreži.");
                using var client = Connect(peer);
                await client.DownloadAsync("/api/update", part, MaxPackage, CheckSpace, progress, linked.Token);
            }

            var package = UpdatePackage.Open(part, _options.UpdateKey);
            // Potpis čuva sadržaj, a ova provjera ne da da nam netko podvali staru, također potpisanu verziju.
            if (package.Version < update.Version) throw new UpdateException("Preuzeta je starija verzija od najavljene, pa je nisam prihvatio.");
            var target = Path.Combine(UpdateDir, UpdatePackage.FileName);
            UpdatePackage.MoveOver(part, target);
            FindPackages();
            return UpdatePackage.Open(target, _options.UpdateKey);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new UpdateException("Nadogradnja se ne može spremiti: " + e.Message, e); }
        finally
        {
            IncomingFile.TryDelete(part);
            Interlocked.Exchange(ref _downloading, 0);
        }
    }

    private IResult OnUpdate(HttpContext ctx)
    {
        if (BestPackage is not { } package) return Error(ErrorCodes.Gone);
        try { return Results.Stream(UpdatePackage.OpenRead(package.File), "application/octet-stream"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Error(ErrorCodes.Gone); }
    }
}
