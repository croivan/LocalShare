using System.Diagnostics.CodeAnalysis;

namespace LocalShare.Core;

/// <summary>
/// Jedna sinkronizirana mapa u radu. Svako računalo gura samo svoje promjene, a <see cref="_gate"/> osigurava
/// da u istom trenutku mijenja samo jedna strana: ili guramo mi, ili smo propusnicu dali drugom računalu.
/// </summary>
internal sealed class SyncSession : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan FullCheck = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetrySoon = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShortCall = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CheckCall = TimeSpan.FromMinutes(10); // druga strana možda prvi put čita velike datoteke
    private const long LeaseIdleMs = 120_000;
    private const int Batch = 200;

    /// <summary>Što se u jednom krugu stvarno promijenilo, za popis aktivnosti.</summary>
    private sealed class Tally
    {
        public int Files, Deleted;
        public long Bytes;
    }

    private sealed class Lease
    {
        public List<SyncItemDto> Items { get; } = [];
        public SemaphoreSlim InUse { get; } = new(1, 1);
        public Tally Tally { get; } = new();
        public long LastActivity = Environment.TickCount64;
    }

    private readonly string _id;
    private readonly SettingsStore _settings;
    private readonly Func<string, Peer?> _findPeer;
    private readonly Func<Peer, PeerClient> _connect;
    private readonly ActivityLog _activity;
    private readonly SyncTree _tree;
    private readonly SyncIndex _index;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _signal = new(1, 1); // krene odmah s prvom provjerom
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _leaseLock = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource _pause = new();
    private Lease? _lease;
    private Task _loop = Task.CompletedTask;
    private long _lastEvent;
    private readonly Dictionary<string, (long Size, long Ticks, string Hash)> _hashes = new(StringComparer.OrdinalIgnoreCase); // da se čekanje na drugo računalo ne plaća ponovnim čitanjem
    private long _receivedBytes;
    private bool _peerOnline;
    private DateTime? _lastSync;
    private DateTime _trashEmptied;

    public SyncSession(SyncFolder folder, SettingsStore settings, string dataDir, Func<string, Peer?> findPeer, Func<Peer, PeerClient> connect, ActivityLog activity)
    {
        _id = folder.Id;
        _settings = settings;
        _findPeer = findPeer;
        _connect = connect;
        _activity = activity;
        _tree = new SyncTree(folder.Folder, folder.Id);
        _index = new SyncIndex(Path.Combine(dataDir, "sinkronizacija", folder.Id + ".json"));
    }

    public SyncStatus Status { get; private set; } = new(SyncState.Checking);
    /// <summary>Sukobi koje korisnik treba vidjeti; stoje dok ih ne potvrdi.</summary>
    public IReadOnlyList<string> Notices { get; private set; } = [];
    public void ClearNotices() => Notices = [];
    public string TrashFolder => Path.Combine(_tree.Root, SyncTree.Trash);

    private SyncFolder? Config => _settings.FindSync(_id);
    private string PeerName(SyncFolder c) => _settings.Find(c.PeerId)?.Name ?? "drugo računalo";

    public void Start() => _loop = Task.Run(RunAsync);

    public void Signal()
    {
        try { if (_signal.CurrentCount == 0) _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public void OnPeersChanged()
    {
        var online = Config is { } c && _findPeer(c.PeerId)?.Status == PeerStatus.Online;
        if (online == _peerOnline) return;
        _peerOnline = online;
        Signal();
    }

    /// <summary>Pauza, nastavak ili prekid s druge strane: prekini što je u tijeku i pogledaj postavke ponovno.</summary>
    public void OnConfigChanged()
    {
        if (Config is not { IsActive: true }) _pause.Cancel();
        Signal();
    }

    // ---------- Petlja ----------

    private async Task RunAsync()
    {
        TimeSpan? retry = null;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(retry ?? FullCheck, _stop.Token);
                // Pričekaj da se kopiranje ili spremanje smiri, ali ne unedogled.
                for (var i = 0; i < 40 && Environment.TickCount64 - Interlocked.Read(ref _lastEvent) < Settle.TotalMilliseconds; i++)
                    await Task.Delay(250, _stop.Token);
                retry = await RoundAsync();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { retry = null; Signal(); } // pauza; sljedeći krug postavlja stanje
            catch (PeerException e) { retry = RetrySoon; Report(SyncState.Error, e.Message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { retry = RetrySoon; Report(SyncState.Error, "Greška diska: " + e.Message); }
        }
    }

    private void Report(SyncState state, string? message = null, long done = 0, long total = 0, IReadOnlyList<string>? problems = null) =>
        Status = new SyncStatus(state, message, done, total, _lastSync) { Problems = problems ?? Status.Problems };

    private async Task<TimeSpan?> RoundAsync()
    {
        if (Config is not { } config) return null;
        if (config.Ended) { StopWatching(); Report(SyncState.Ended, $"{PeerName(config)} je prekinulo sinkronizaciju.", problems: []); return null; }
        if (config.Paused) { StopWatching(); Report(SyncState.Paused, problems: []); return null; }
        if (_pause.IsCancellationRequested) _pause = new CancellationTokenSource();
        if (!_tree.IsAvailable())
        {
            StopWatching();
            Report(SyncState.Error, "Mapa nije dostupna. Ako je na vanjskom disku, priključi ga; ako je premještena ili obrisana, ukloni sinkronizaciju i postavi je ponovno.", problems: []);
            return RetrySoon;
        }
        if (_trashEmptied != DateTime.Today) { _trashEmptied = DateTime.Today; _tree.EmptyOldTrash(); }

        if (!config.CanSend)
        {
            if (_lease is null) Report(IsOnline(config) ? SyncState.UpToDate : SyncState.Waiting, IsOnline(config) ? null : $"Čekam da se {PeerName(config)} pojavi na mreži.");
            return null;
        }

        Watch();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _pause.Token);
        await _gate.WaitAsync(linked.Token);
        try { return await PushAsync(config, linked.Token); }
        finally
        {
            _gate.Release();
            _index.Save();
        }
    }

    private bool IsOnline(SyncFolder c) => _findPeer(c.PeerId)?.Status == PeerStatus.Online;

    [MemberNotNull(nameof(_watcher))]
    private void Watch()
    {
        if (_watcher is not null) return;
        _watcher = new FileSystemWatcher(_tree.Root)
        {
            IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        void Touched(object _, FileSystemEventArgs e)
        {
            if (e.Name?.StartsWith(".slanje-", StringComparison.OrdinalIgnoreCase) == true) return;
            Interlocked.Exchange(ref _lastEvent, Environment.TickCount64);
            Signal();
        }
        _watcher.Changed += Touched;
        _watcher.Created += Touched;
        _watcher.Deleted += Touched;
        _watcher.Renamed += Touched;
        _watcher.Error += (_, _) => Signal(); // previše promjena odjednom: potpuna provjera ionako vidi sve
        _watcher.EnableRaisingEvents = true;
    }

    private void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    // ---------- Guranje vlastitih promjena ----------

    private sealed record Change(string Key, SyncTree.Item Item, SyncItemDto Dto);

    private async Task<TimeSpan?> PushAsync(SyncFolder config, CancellationToken ct)
    {
        if (Status.State is SyncState.Checking or SyncState.Paused or SyncState.Error) Report(SyncState.Checking, problems: []);
        var listing = _tree.List(ct);
        // Disk se mogao odspojiti usred čitanja; tada popis nije potpun.
        if (!_tree.IsAvailable()) return RetrySoon;

        var problems = new List<string>(listing.Problems);
        TimeSpan? retry = null;
        void Later(TimeSpan t) => retry = retry is { } r && r < t ? r : t;

        var changes = new List<Change>();
        foreach (var (key, item) in listing.Items.OrderBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var known = _index.Find(key);
            if (item.IsFolder)
            {
                if (known is not { IsFolder: true }) changes.Add(new Change(key, item, new SyncItemDto(key, 0, "", null, DateTime.UnixEpoch)));
                continue;
            }
            if (known is { IsFolder: false, Gone: false } && known.Size == item.Size && known.Ticks == item.Ticks) continue;
            if (DateTime.UtcNow.Ticks - item.Ticks is >= 0 and < 2 * TimeSpan.TicksPerSecond) { Later(TimeSpan.FromSeconds(3)); continue; }
            string hash;
            try
            {
                if (_hashes.TryGetValue(key, out var cached) && cached.Size == item.Size && cached.Ticks == item.Ticks) hash = cached.Hash;
                else
                {
                    hash = await SyncTree.HashAsync(item.FullPath, ct);
                    var after = new FileInfo(item.FullPath);
                    if (!after.Exists || after.Length != item.Size || after.LastWriteTimeUtc.Ticks != item.Ticks) { Later(TimeSpan.FromSeconds(3)); continue; }
                    _hashes[key] = (item.Size, item.Ticks, hash);
                }
            }
            catch (FileNotFoundException) { Later(TimeSpan.FromSeconds(3)); continue; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{key}: koristi je drugi program, pokušat ću ponovno");
                Later(RetrySoon);
                continue;
            }
            if (known is { Gone: false } && known.Hash == hash) _index.Set(key, known with { Size = item.Size, Ticks = item.Ticks });
            else changes.Add(new Change(key, item, new SyncItemDto(key, item.Size, hash, known is { IsFolder: false } ? known.Hash : null, new DateTime(item.Ticks, DateTimeKind.Utc))));
        }

        var deletions = new List<SyncItemDto>();
        foreach (var (key, entry) in _index.Snapshot())
        {
            if (entry.Gone || listing.Items.ContainsKey(key) || listing.IsUnknown(key)) continue;
            if (config.SharesDeletes) deletions.Add(new SyncItemDto(key, entry.Size, entry.Hash, entry.Hash, DateTime.UnixEpoch));
            else if (entry.IsFolder) _index.Remove(key);
            else _index.Set(key, entry with { Gone = true });
        }

        var name = PeerName(config);
        if (_findPeer(config.PeerId) is not { Status: PeerStatus.Online } peer)
        {
            var count = changes.Count(c => !c.Item.IsFolder) + deletions.Count(d => d.Hash.Length > 0);
            Report(SyncState.Waiting, $"Čekam da se {name} pojavi na mreži." + (count > 0 ? $" Promjena na čekanju: {count}." : ""), problems: problems);
            return retry;
        }
        if (changes.Count == 0 && deletions.Count == 0)
        {
            Report(SyncState.UpToDate, problems: problems);
            return retry;
        }

        using var client = _connect(peer);
        var url = $"/api/sync/{_id}/";
        try
        {
            await client.PostAsync(url + "begin", new { }, ct, ShortCall);
        }
        catch (PeerException e) when (e.Code == ErrorCodes.Busy)
        {
            // Druga strana upravo gura svoje. Slučajan razmak da se ne sudaramo u krug.
            return TimeSpan.FromMilliseconds(Random.Shared.Next(500, 4000));
        }
        catch (PeerException e) when (e.Code == ErrorCodes.Paused)
        {
            Report(SyncState.Waiting, $"Sinkronizacija je pauzirana na računalu {name}.", problems: problems);
            return TimeSpan.FromMinutes(1);
        }
        catch (PeerException e) when (e.Code == ErrorCodes.Gone)
        {
            Report(SyncState.Error, $"{name} više ne sinkronizira ovu mapu.", problems: problems);
            return TimeSpan.FromMinutes(1);
        }

        var tally = new Tally();
        try
        {
            await PushChangesAsync(client, url, name, changes, problems, Later, tally, ct);
            await PushDeletionsAsync(client, url, name, deletions, problems, Later, tally, ct);
        }
        finally
        {
            Record(ActivityKind.SyncedOut, tally);
            try { await client.PostAsync(url + "end", new { }, CancellationToken.None, TimeSpan.FromSeconds(3)); }
            catch (PeerException) { } // propusnica sama istekne
        }
        _lastSync = DateTime.Now;
        Report(SyncState.UpToDate, problems: problems);
        return retry;
    }

    private async Task PushChangesAsync(PeerClient client, string url, string name, List<Change> changes, List<string> problems, Action<TimeSpan> later, Tally tally, CancellationToken ct)
    {
        var send = new List<(int Number, Change Change)>();
        Report(SyncState.Syncing, "Uspoređujem datoteke…", problems: problems);
        foreach (var batch in changes.Chunk(Batch))
        {
            var reply = await client.PostAsync<SyncCheckReply>(url + "check", new SyncCheckDto([.. batch.Select(c => c.Dto)]), ct, CheckCall);
            if (reply.Verdicts?.Count != batch.Length) throw new PeerException($"{name} je poslalo neispravan odgovor.");
            for (var i = 0; i < batch.Length; i++)
            {
                if (reply.Verdicts[i] == SyncVerdict.Send) send.Add((reply.First + i, batch[i]));
                else if (reply.Verdicts[i] == SyncVerdict.Same) Agree(batch[i]);
                else Problem(batch[i].Key, reply.Verdicts[i], name, problems, later);
            }
        }

        var total = send.Sum(s => s.Change.Item.Size);
        long done = 0;
        var saved = Environment.TickCount64;
        foreach (var (number, change) in send)
        {
            Report(SyncState.Syncing, change.Key, done, total, problems);
            var before = done;
            FileStream file;
            try
            {
                file = new FileStream(change.Item.FullPath, new FileStreamOptions
                {
                    Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 0,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { later(RetrySoon); continue; }

            await using (file)
            {
                if (file.Length != change.Item.Size) { later(TimeSpan.FromSeconds(3)); continue; }
                var content = new FileUploadContent(file, change.Item.Size, n => { done += n; Report(SyncState.Syncing, change.Key, done, total, problems); });
                try
                {
                    await client.PutAsync($"{url}file/{number}", content, ct);
                    Agree(change);
                    tally.Files++;
                    tally.Bytes += change.Item.Size;
                }
                catch (PeerException e) when (content.ReadError is not null || e.Code is ErrorCodes.BadChecksum)
                {
                    later(TimeSpan.FromSeconds(3)); // promijenila se dok smo je slali
                }
                catch (PeerException e) when (e.Code is SyncVerdict.Locked or SyncVerdict.TypeClash or SyncVerdict.BadName)
                {
                    Problem(change.Key, e.Code, name, problems, later);
                }
            }
            done = before + change.Item.Size;
            if (Environment.TickCount64 - saved > 10_000) { _index.Save(); saved = Environment.TickCount64; }
        }
    }

    private void Record(ActivityKind kind, Tally tally)
    {
        if (tally is { Files: 0, Deleted: 0 } || Config is not { } config) return;
        _activity.Add(new ActivityEntry(DateTime.Now, kind, config.Name, PeerName(config), TransferState.Completed)
        {
            SyncId = _id, TotalFiles = tally.Files, DoneFiles = tally.Files, Deleted = tally.Deleted, Bytes = tally.Bytes, SavedPath = config.Folder,
        });
    }

    private void Agree(Change c)
    {
        _index.Set(c.Key, new SyncIndex.Entry(c.Dto.Hash, c.Item.Size, c.Item.Ticks));
        _hashes.Remove(c.Key);
    }

    private static void Problem(string key, string verdict, string name, List<string> problems, Action<TimeSpan> later)
    {
        problems.Add($"{key}: " + verdict switch
        {
            SyncVerdict.Locked => $"otvorena je na računalu {name}, pokušat ću ponovno",
            SyncVerdict.TypeClash => "na jednom računalu je mapa, a na drugom datoteka istog imena",
            _ => $"{name} ne može spremiti takvo ime",
        });
        if (verdict == SyncVerdict.Locked) later(RetrySoon);
    }

    private async Task PushDeletionsAsync(PeerClient client, string url, string name, List<SyncItemDto> deletions, List<string> problems, Action<TimeSpan> later, Tally tally, CancellationToken ct)
    {
        // Prvo datoteke, pa mape od najdublje prema gore.
        var ordered = deletions.OrderBy(d => d.Hash.Length == 0).ThenByDescending(d => d.Path.Count(c => c == '/'));
        foreach (var batch in ordered.Chunk(Batch))
        {
            var reply = await client.PostAsync<SyncDeleteReply>(url + "delete", new SyncDeleteDto([.. batch]), ct, CheckCall);
            for (var i = 0; i < Math.Min(batch.Length, reply.Verdicts?.Count ?? 0); i++)
            {
                if (reply.Verdicts![i] == SyncVerdict.Deleted && batch[i].Hash.Length > 0) tally.Deleted++;
                if (reply.Verdicts[i] is SyncVerdict.Deleted or SyncVerdict.Kept) _index.Remove(batch[i].Path);
                else Problem(batch[i].Path, reply.Verdicts[i], name, problems, later);
            }
        }
    }

    // ---------- Primanje tuđih promjena ----------

    public string? Begin()
    {
        if (Config is not { Ended: false } config) return ErrorCodes.Gone;
        if (config.Paused) return ErrorCodes.Paused;
        if (!config.CanReceive) return ErrorCodes.NotAllowed;
        if (!_tree.IsAvailable()) return ErrorCodes.CannotWrite;
        ReleaseStaleLease();
        if (!_gate.Wait(0)) return ErrorCodes.Busy;
        lock (_leaseLock) _lease = new Lease();
        Interlocked.Exchange(ref _receivedBytes, 0);
        return null;
    }

    private async Task<Lease?> UseLeaseAsync(CancellationToken ct)
    {
        Lease? lease;
        lock (_leaseLock) lease = _lease;
        if (lease is null) return null;
        await lease.InUse.WaitAsync(ct);
        lock (_leaseLock)
        {
            if (_lease == lease && Config is { IsActive: true, CanReceive: true }) return lease;
        }
        lease.InUse.Release();
        return null;
    }

    private static void Done(Lease lease)
    {
        lease.LastActivity = Environment.TickCount64;
        lease.InUse.Release();
    }

    public void ReleaseStaleLease()
    {
        lock (_leaseLock)
        {
            if (_lease is not { } lease || Environment.TickCount64 - lease.LastActivity < LeaseIdleMs || !lease.InUse.Wait(0)) return;
            lease.InUse.Release();
            CloseLease();
        }
    }

    private void CloseLease()
    {
        if (_lease is { } lease) Record(ActivityKind.SyncedIn, lease.Tally);
        _lease = null;
        _gate.Release();
        Signal(); // imamo li sad mi što poslati (npr. kopije sukoba)?
    }

    public async Task EndAsync(CancellationToken ct)
    {
        if (await UseLeaseAsync(ct) is not { } lease) return;
        lock (_leaseLock) if (_lease == lease) CloseLease();
        lease.InUse.Release();
        _index.Save();
        _tree.ClearStaging();
        _lastSync = DateTime.Now;
        if (Config is { IsActive: true }) Report(SyncState.UpToDate);
    }

    public async Task<(string? Error, SyncCheckReply? Reply)> CheckAsync(SyncCheckDto dto, CancellationToken ct)
    {
        if (dto.Items is not { Count: <= 1000 } items || items.Any(i => i?.Hash is null || i.Size < 0)) return (ErrorCodes.BadRequest, null);
        if (await UseLeaseAsync(ct) is not { } lease) return (ErrorCodes.Gone, null);
        try
        {
            var first = lease.Items.Count;
            if (first > 2_000_000) return (ErrorCodes.BadRequest, null);
            Report(SyncState.Syncing, "Uspoređujem datoteke…", problems: []);
            var verdicts = new List<string>(items.Count);
            long need = 0;
            foreach (var item in items)
            {
                lease.LastActivity = Environment.TickCount64;
                lease.Items.Add(item);
                var verdict = await CheckItemAsync(item, ct);
                if (verdict == SyncVerdict.Send) need += item.Size;
                verdicts.Add(verdict);
            }
            if (LocalShareNode.FreeSpace(_tree.Root) is { } free && free - 50_000_000 < need)
            {
                Report(SyncState.Error, "Na disku nema dovoljno mjesta.");
                return (ErrorCodes.NoSpace, null);
            }
            return (null, new SyncCheckReply(first, verdicts));
        }
        finally { Done(lease); }
    }

    private async Task<string> CheckItemAsync(SyncItemDto item, CancellationToken ct)
    {
        try
        {
            if (!SyncTree.IsValidKey(item.Path) || _tree.PassesThroughLink(item.Path)) return SyncVerdict.BadName;
            var path = _tree.PathOf(item.Path);
            if (item.Hash.Length == 0)
            {
                if (File.Exists(path)) return SyncVerdict.TypeClash;
                Directory.CreateDirectory(path);
                _index.Set(item.Path, new SyncIndex.Entry("", 0, 0));
                return SyncVerdict.Same;
            }
            if (Directory.Exists(path)) return SyncVerdict.TypeClash;
            if (await _tree.CurrentHashAsync(item.Path, _index, ct) != item.Hash) return SyncVerdict.Send;
            Remember(item);
            return SyncVerdict.Same;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return SyncVerdict.Locked; }
    }

    private void Remember(SyncItemDto item)
    {
        var file = new FileInfo(_tree.PathOf(item.Path));
        _index.Set(item.Path, new SyncIndex.Entry(item.Hash, file.Length, file.LastWriteTimeUtc.Ticks));
    }

    public async Task<string?> ReceiveAsync(int number, long? length, Stream body, CancellationToken aborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, _stop.Token, _pause.Token);
        var ct = linked.Token;
        if (await UseLeaseAsync(ct) is not { } lease) return ErrorCodes.Gone;
        string? part = null;
        try
        {
            if (number < 0 || number >= lease.Items.Count) return ErrorCodes.BadRequest;
            var item = lease.Items[number];
            if (item.Hash.Length == 0 || length != item.Size + 32) return ErrorCodes.BadRequest;
            if (!SyncTree.IsValidKey(item.Path) || _tree.PassesThroughLink(item.Path)) return SyncVerdict.BadName;
            if (!_tree.IsAvailable()) return ErrorCodes.CannotWrite;

            part = _tree.NewStagingFile();
            var hash = await IncomingFile.WriteAsync(part, item.Size, body, n =>
            {
                lease.LastActivity = Environment.TickCount64;
                Report(SyncState.Syncing, item.Path, Interlocked.Add(ref _receivedBytes, n));
            }, ct);
            if (hash != item.Hash) return ErrorCodes.BadChecksum;
            IncomingFile.SetModified(part, item.ModifiedUtc);
            IncomingFile.RestoreExecutable(part, item.Path, _tree.PathOf(item.Path));

            try
            {
                if (Directory.Exists(_tree.PathOf(item.Path))) return SyncVerdict.TypeClash;
                var current = await _tree.CurrentHashAsync(item.Path, _index, ct);
                if (current != item.Hash)
                {
                    // Ako je naša verzija još ona o kojoj smo se zadnji put složili, slobodno je zamijeni. Inače su mijenjale obje strane.
                    var untouched = current is null || current == item.Base || current == _index.Find(item.Path)?.Hash;
                    var label = untouched ? null : ConflictLabel();
                    if (_tree.Replace(item.Path, part, label) is { } copy)
                        Notices = [.. Notices.TakeLast(9), $"„{item.Path}” je promijenjena na oba računala. Verzija s ovog računala sačuvana je kao „{copy}”."];
                }
                Remember(item);
                lease.Tally.Files++;
                lease.Tally.Bytes += item.Size;
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return SyncVerdict.Locked; }
        }
        finally
        {
            if (part is not null) IncomingFile.TryDelete(part);
            Done(lease);
        }
    }

    private string ConflictLabel()
    {
        var label = $"{_settings.DeviceName}, {DateTime.Now:yyyy-MM-dd HH.mm}";
        return Names.SafeSegments(label.Replace('/', '_'))![0];
    }

    public async Task<(string? Error, SyncDeleteReply? Reply)> DeleteAsync(SyncDeleteDto dto, CancellationToken ct)
    {
        if (dto.Items is not { Count: <= 1000 } items || items.Any(i => i?.Hash is null)) return (ErrorCodes.BadRequest, null);
        if (await UseLeaseAsync(ct) is not { } lease) return (ErrorCodes.Gone, null);
        try
        {
            if (Config is not { SharesDeletes: true }) return (ErrorCodes.NotAllowed, null);
            var verdicts = new List<string>(items.Count);
            foreach (var item in items)
            {
                lease.LastActivity = Environment.TickCount64;
                var verdict = await DeleteItemAsync(item, ct);
                if (verdict == SyncVerdict.Deleted && item.Hash.Length > 0) lease.Tally.Deleted++;
                verdicts.Add(verdict);
            }
            return (null, new SyncDeleteReply(verdicts));
        }
        finally { Done(lease); }
    }

    private async Task<string> DeleteItemAsync(SyncItemDto item, CancellationToken ct)
    {
        try
        {
            if (!SyncTree.IsValidKey(item.Path) || _tree.PassesThroughLink(item.Path)) return SyncVerdict.BadName;
            var path = _tree.PathOf(item.Path);
            if (item.Hash.Length == 0)
            {
                if (File.Exists(path)) return SyncVerdict.Kept;
                if (!_tree.RemoveFolderIfEmpty(item.Path)) return SyncVerdict.Kept;
                _index.Remove(item.Path);
                return SyncVerdict.Deleted;
            }
            if (Directory.Exists(path)) return SyncVerdict.Kept;
            var current = await _tree.CurrentHashAsync(item.Path, _index, ct);
            if (current is not null)
            {
                // Ovdje je u međuvremenu mijenjana: izmjena pobjeđuje brisanje.
                if (current != item.Base && current != _index.Find(item.Path)?.Hash) return SyncVerdict.Kept;
                _tree.MoveToTrash(item.Path);
            }
            _index.Remove(item.Path);
            return SyncVerdict.Deleted;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return SyncVerdict.Locked; }
    }

    // ---------- Kraj ----------

    public async Task StopAsync(bool forget)
    {
        await _stop.CancelAsync();
        StopWatching();
        await _loop;
        if (forget) _index.Delete();
        else _index.Save();
        _tree.ClearStaging();
    }

    public void Dispose()
    {
        StopWatching();
        _stop.Dispose();
    }
}
