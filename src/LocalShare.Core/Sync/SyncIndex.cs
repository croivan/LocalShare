using System.Text.Json;

namespace LocalShare.Core;

/// <summary>
/// Zadnje stanje o kojem su se računala složila. Po njemu se zna što je promijenjeno ovdje, a što tamo.
/// Ako se izgubi, ništa se ne briše: iste datoteke se ponovno prepoznaju po sadržaju.
/// </summary>
internal sealed class SyncIndex
{
    /// <summary>Hash je prazan za mapu. Gone: ovdje obrisano, ali se brisanje namjerno ne prenosi.</summary>
    public sealed record Entry(string Hash, long Size, long Ticks, bool Gone = false)
    {
        [System.Text.Json.Serialization.JsonIgnore] public bool IsFolder => Hash.Length == 0;
    }

    private readonly string _file;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries;
    private bool _dirty;

    public SyncIndex(string file)
    {
        _file = file;
        Dictionary<string, Entry>? loaded = null;
        try { if (File.Exists(file)) loaded = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(file)); }
        catch (JsonException) { }
        _entries = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in loaded ?? []) _entries[key] = entry;
    }

    public Entry? Find(string key) { lock (_lock) return _entries.GetValueOrDefault(key); }
    public void Set(string key, Entry entry) { lock (_lock) { _entries[key] = entry; _dirty = true; } }
    public void Remove(string key) { lock (_lock) _dirty |= _entries.Remove(key); }
    public List<KeyValuePair<string, Entry>> Snapshot() { lock (_lock) return [.. _entries]; }

    public void Save()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_entries));
            File.Move(temp, _file, overwrite: true);
            _dirty = false;
        }
    }

    public void Delete() => IncomingFile.TryDelete(_file);
}
