using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalShare.Core;

[JsonConverter(typeof(JsonStringEnumConverter<ActivityKind>))]
public enum ActivityKind { Sent, Received, SyncedOut, SyncedIn }

/// <summary>Jedan završeni prijenos ili jedan krug sinkronizacije.</summary>
public sealed record ActivityEntry(DateTime Time, ActivityKind Kind, string Title, string PeerName, TransferState State)
{
    public int TotalFiles { get; init; }
    public int DoneFiles { get; init; }
    public int Deleted { get; init; }
    public long Bytes { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];
    public int MoreProblems { get; init; }
    public string? SavedPath { get; init; }
    public string? SyncId { get; init; }
    [JsonIgnore] public bool IsSync => Kind is ActivityKind.SyncedOut or ActivityKind.SyncedIn;
}

/// <summary>Povijest za prikaz, najnovije prvo. Ostaje i nakon gašenja programa, samo na ovom računalu.</summary>
public sealed class ActivityLog
{
    private const int Limit = 100;
    private const int ProblemLimit = 5;
    /// <summary>Uzastopne sitne promjene iste mape prikazuju se kao jedna stavka.</summary>
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly string _file;
    private List<ActivityEntry> _entries;

    public ActivityLog(string dataDir)
    {
        _file = Path.Combine(dataDir, "aktivnost.json");
        _entries = Load();
    }

    /// <summary>Stiže s pozadinske dretve.</summary>
    public event Action? Changed;

    public IReadOnlyList<ActivityEntry> Entries { get { lock (_lock) return [.. _entries]; } }

    internal void Add(Transfer t) => Add(new ActivityEntry(DateTime.Now, t.Incoming ? ActivityKind.Received : ActivityKind.Sent, t.Title, t.PeerName, t.State)
    {
        TotalFiles = t.TotalFiles, DoneFiles = t.DoneFiles, Bytes = t.TotalBytes, Error = t.Error, SavedPath = t.SavedPath,
        Problems = [.. t.Problems.Take(ProblemLimit)], MoreProblems = Math.Max(0, t.Problems.Count - ProblemLimit),
    });

    internal void Add(ActivityEntry entry)
    {
        lock (_lock)
        {
            if (entry.SyncId is { } id && _entries.FindIndex(e => e.SyncId == id && e.Kind == entry.Kind) is >= 0 and var i && entry.Time - _entries[i].Time < Together)
            {
                var last = _entries[i];
                _entries.RemoveAt(i);
                entry = entry with { TotalFiles = entry.TotalFiles + last.TotalFiles, DoneFiles = entry.DoneFiles + last.DoneFiles, Deleted = entry.Deleted + last.Deleted, Bytes = entry.Bytes + last.Bytes };
            }
            _entries.Insert(0, entry);
            if (_entries.Count > Limit) _entries.RemoveRange(Limit, _entries.Count - Limit);
            Save();
        }
        Changed?.Invoke();
    }

    public void Remove(Predicate<ActivityEntry> which)
    {
        lock (_lock) { _entries.RemoveAll(which); Save(); }
        Changed?.Invoke();
    }

    private List<ActivityEntry> Load()
    {
        try
        {
            return File.Exists(_file) && JsonSerializer.Deserialize<List<ActivityEntry>>(File.ReadAllText(_file)) is { } list
                ? [.. list.Where(e => e is { Title: not null, PeerName: not null, Problems: not null })] : [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    // Povijest nije važna kao prijenos: ako se ne može spremiti, ostaje samo u memoriji.
    private void Save()
    {
        try
        {
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_entries));
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
