using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalShare.Core;

public sealed record TrustedDevice(string Id, string Name, bool AutoAccept = false, string? LastAddress = null, int LastPort = 0);

/// <summary>Postavke i popis uparenih uređaja. Svaka promjena odmah ide na disk.</summary>
public sealed class SettingsStore
{
    private sealed record Data(string DeviceName, string ReceiveFolder, List<TrustedDevice> Devices, List<SyncFolder> Syncs, bool RunInBackground = false, bool CheckOnline = true);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Lock _lock = new();
    private readonly string _file;
    private Data _data;

    public SettingsStore(string dataDir, string? defaultReceiveFolder = null)
    {
        _file = Path.Combine(dataDir, "postavke.json");
        var defaults = new Data(
            Names.Clean(Environment.MachineName, "Računalo"),
            defaultReceiveFolder ?? Path.Combine(DownloadsFolder(), "LocalShare"),
            [], []);
        _data = Load(defaults);
    }

    public string DeviceName
    {
        get { lock (_lock) return _data.DeviceName; }
        set { lock (_lock) { _data = _data with { DeviceName = Names.Clean(value, _data.DeviceName) }; Save(); } }
    }

    public string ReceiveFolder
    {
        get { lock (_lock) return _data.ReceiveFolder; }
        set { lock (_lock) { _data = _data with { ReceiveFolder = Path.GetFullPath(value) }; Save(); } }
    }

    public IReadOnlyList<TrustedDevice> Devices { get { lock (_lock) return [.. _data.Devices]; } }

    public TrustedDevice? Find(string id) { lock (_lock) return _data.Devices.Find(d => d.Id == id); }

    public void Trust(string id, string name)
    {
        lock (_lock)
        {
            var i = _data.Devices.FindIndex(d => d.Id == id);
            if (i < 0) _data.Devices.Add(new TrustedDevice(id, name));
            else _data.Devices[i] = _data.Devices[i] with { Name = name };
            Save();
        }
    }

    public void Forget(string id)
    {
        lock (_lock) { if (_data.Devices.RemoveAll(d => d.Id == id) > 0) Save(); }
    }

    public void Update(string id, Func<TrustedDevice, TrustedDevice> change)
    {
        lock (_lock)
        {
            var i = _data.Devices.FindIndex(d => d.Id == id);
            if (i < 0) return;
            var next = change(_data.Devices[i]);
            if (next == _data.Devices[i]) return;
            _data.Devices[i] = next;
            Save();
        }
    }

    /// <summary>Zatvaranjem prozora aplikacija nastavlja raditi kod sata.</summary>
    public bool RunInBackground
    {
        get { lock (_lock) return _data.RunInBackground; }
        set { lock (_lock) { if (_data.RunInBackground == value) return; _data = _data with { RunInBackground = value }; Save(); } }
    }

    /// <summary>Traži nove verzije na GitHubu. To je jedino što program radi izvan kućne mreže.</summary>
    public bool CheckOnline
    {
        get { lock (_lock) return _data.CheckOnline; }
        set { lock (_lock) { if (_data.CheckOnline == value) return; _data = _data with { CheckOnline = value }; Save(); } }
    }

    public IReadOnlyList<SyncFolder> Syncs { get { lock (_lock) return [.. _data.Syncs]; } }
    public SyncFolder? FindSync(string id) { lock (_lock) return _data.Syncs.Find(s => s.Id == id); }
    public void AddSync(SyncFolder sync) { lock (_lock) { _data.Syncs.Add(sync); Save(); } }
    public void RemoveSync(string id) { lock (_lock) { if (_data.Syncs.RemoveAll(s => s.Id == id) > 0) Save(); } }

    public void UpdateSync(string id, Func<SyncFolder, SyncFolder> change)
    {
        lock (_lock)
        {
            var i = _data.Syncs.FindIndex(s => s.Id == id);
            if (i < 0) return;
            _data.Syncs[i] = change(_data.Syncs[i]);
            Save();
        }
    }

    private Data Load(Data defaults)
    {
        if (!File.Exists(_file)) return defaults;
        try
        {
            var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(_file));
            return d is null ? defaults : new Data(d.DeviceName ?? defaults.DeviceName, d.ReceiveFolder ?? defaults.ReceiveFolder, d.Devices ?? [], d.Syncs ?? [], d.RunInBackground, d.CheckOnline);
        }
        catch (JsonException)
        {
            File.Move(_file, _file + ".neispravno", overwrite: true);
            return defaults;
        }
    }

    private void Save()
    {
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
        File.Move(temp, _file, overwrite: true);
    }

    private static string DownloadsFolder()
    {
        if (OperatingSystem.IsWindows() &&
            SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var p) == 0)
        {
            var path = Marshal.PtrToStringUni(p);
            Marshal.FreeCoTaskMem(p);
            if (!string.IsNullOrEmpty(path)) return path;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);
}
