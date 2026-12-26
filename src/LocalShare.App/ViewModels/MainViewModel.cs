using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

/// <summary>Ono što prozor radi za model: birači datoteka i sustav.</summary>
public interface IShell
{
    Task<IReadOnlyList<string>> PickFilesAsync();
    Task<IReadOnlyList<string>> PickFoldersAsync(string title);
    void Reveal(string path);
    void OpenMacPrivacy();
    bool CanUpdate { get; }
    /// <summary>Priprema novu verziju; vraćena radnja gasi program i pokreće zamjenu.</summary>
    Task<Func<Task>> PrepareUpdateAsync(UpdatePackage package);
    bool CanAutostart { get; }
    bool Autostart { get; set; }
    void DemandAttention();
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly LocalShareNode _node;
    private readonly DispatcherTimer _timer;
    private readonly List<object> _requests = [];
    private object? _dialog;
    private int _ticks;
    private bool _checkingFirewall;

    public MainViewModel(LocalShareNode node, IShell shell)
    {
        _node = node;
        Shell = shell;
        DeviceName = node.Settings.DeviceName;
        ReceiveFolder = node.Settings.ReceiveFolder;
        node.PeersChanged += () => Dispatcher.UIThread.Post(RefreshDevices);
        node.PairingStarted += s => Dispatcher.UIThread.Post(() => _ = ShowPairingAsync(s));
        node.OfferReceived += o => Dispatcher.UIThread.Post(() => _ = ShowOfferAsync(o));
        node.SyncInvited += i => Dispatcher.UIThread.Post(() => _ = ShowRequestAsync(new SyncInviteViewModel(this, i), i.Decision));
        node.SyncsChanged += () => Dispatcher.UIThread.Post(RefreshSyncs);
        node.TransferAdded += t => Dispatcher.UIThread.Post(() =>
        {
            Transfers.Insert(0, new TransferViewModel(this, t));
            OnPropertyChanged(nameof(HasTransfers));
        });
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick());
    }

    public IShell Shell { get; }
    public ObservableCollection<DeviceViewModel> Devices { get; } = [];
    public ObservableCollection<TransferViewModel> Transfers { get; } = [];
    public string SearchHint { get; } =
        "Otvori LocalShare i na drugom računalu. Oba moraju biti spojena na istu mrežu; gostujući Wi-Fi obično ne dopušta da se uređaji vide.";
    public ObservableCollection<SyncViewModel> Syncs { get; } = [];
    public bool HasSyncs => Syncs.Count > 0;
    public bool CanSync => _node.Settings.Devices.Count > 0 || HasSyncs;
    public bool RunsInBackground => _node.Settings.RunInBackground;
    public static string BackgroundHint { get; } = "LocalShare će nastaviti raditi i kad zatvoriš prozor: ostaje kao ikona " + (OperatingSystem.IsMacOS() ? "u traci izbornika." : "kod sata.");
    public int DeviceColumns => Devices.Count > 1 ? 2 : 1;
    public bool HasDevices => Devices.Count > 0;
    public bool HasTransfers => Transfers.Count > 0;
    public bool HasActiveTransfers => Transfers.Any(t => t.Transfer.IsActive);

    [ObservableProperty] public partial string DeviceName { get; private set; }
    [ObservableProperty] public partial string ReceiveFolder { get; private set; }
    [ObservableProperty] public partial string AddressText { get; private set; } = "";
    [ObservableProperty] public partial string? Notice { get; private set; }
    [ObservableProperty] public partial bool FirewallNeedsAction { get; private set; }
    [ObservableProperty] public partial bool LocalNetworkBlocked { get; private set; }
    [ObservableProperty] public partial bool FirewallBusy { get; private set; }

    /// <summary>Otvoreni prozorčić preko sučelja ili null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial object? Overlay { get; private set; }
    public bool HasOverlay => Overlay is not null;

    public async Task StartAsync()
    {
        try
        {
            await _node.StartAsync();
            if (_node.DiscoveryError is not null)
                Notice = "Automatsko pronalaženje ne radi na ovom računalu. Računala možeš dodati po IP adresi.";
        }
        catch (Exception e)
        {
            Program.Log(e);
            Notice = "LocalShare se nije uspio pokrenuti: " + e.Message;
            return;
        }
        RefreshAddress();
        RefreshDevices();
        RefreshUpdate();
        RefreshSyncs();
        _timer.Start();
        await CheckFirewallAsync();
    }

    private void Tick()
    {
        foreach (var t in Transfers)
            if (t.IsActive) t.Refresh();
        RefreshSyncs();
        if (UpdateBusy) UpdatePercent = 100 * Volatile.Read(ref _updateProgress);
        if (++_ticks % 20 != 0) return;
        RefreshAddress();
        LocalNetworkBlocked = _node.LocalNetworkBlocked && !_node.Peers.Any(p => p.Status == PeerStatus.Online); // obrnuta veza radi i bez dopuštenja
        if (FirewallNeedsAction) _ = CheckFirewallAsync();
        if (HasActiveTransfers || _node.IsSyncing) SleepGuard.KeepAwake();
    }

    private void RefreshAddress()
    {
        var addresses = LocalShareNode.LocalAddresses();
        var port = _node.Port == LocalShareNode.DefaultPort ? "" : ":" + _node.Port;
        AddressText = addresses.Count == 0 ? "Nema mreže" : string.Join("  ·  ", addresses.Take(2).Select(a => a + port));
    }

    private void RefreshDevices()
    {
        var peers = _node.Peers.ToDictionary(p => p.Id);
        var trusted = _node.Settings.Devices.ToDictionary(d => d.Id);
        for (var i = Devices.Count - 1; i >= 0; i--)
            if (!peers.ContainsKey(Devices[i].Id) && !trusted.ContainsKey(Devices[i].Id)) Devices.RemoveAt(i);
        foreach (var id in trusted.Keys.Concat(peers.Keys).Distinct())
        {
            var vm = Devices.FirstOrDefault(d => d.Id == id);
            if (vm is null) Devices.Add(vm = new DeviceViewModel(this, id));
            vm.Update(peers.GetValueOrDefault(id), trusted.GetValueOrDefault(id));
        }
        RefreshUpdate();
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(DeviceColumns));
        OnPropertyChanged(nameof(CanSync));
    }

    // ---------- Sinkronizacija ----------

    private void RefreshSyncs()
    {
        var folders = _node.Settings.Syncs;
        for (var i = Syncs.Count - 1; i >= 0; i--)
            if (folders.All(f => f.Id != Syncs[i].Id)) Syncs.RemoveAt(i);
        foreach (var f in folders)
        {
            var vm = Syncs.FirstOrDefault(s => s.Id == f.Id);
            if (vm is null) Syncs.Add(vm = new SyncViewModel(this, f.Id));
            vm.Update(f, _node.Settings.Find(f.PeerId)?.Name ?? "uklonjeno računalo", _node.SyncStatusOf(f.Id), _node.SyncNoticesOf(f.Id));
        }
        OnPropertyChanged(nameof(HasSyncs));
        OnPropertyChanged(nameof(CanSync));
    }

    [RelayCommand]
    private void OpenSyncSetup()
    {
        var online = _node.Peers.Where(p => p.Status == PeerStatus.Online).Select(p => p.Id).ToHashSet();
        ShowDialog(new SyncSetupViewModel(this, [.. _node.Settings.Devices.Where(d => online.Contains(d.Id)).Select(d => new DeviceChoice(d.Id, d.Name))]));
    }

    public string? CheckSyncFolder(string folder) => _node.CheckSyncFolder(folder);

    public async Task CreateSyncAsync(string peerId, string folder, SyncDirection direction, bool deletes, bool startWithComputer, CancellationToken ct)
    {
        await _node.CreateSyncAsync(peerId, folder, direction, deletes, ct);
        PrepareBackground(startWithComputer);
    }

    /// <summary>Sinkronizacija ima smisla samo ako program radi i bez prozora.</summary>
    public void PrepareBackground(bool startWithComputer)
    {
        _node.Settings.RunInBackground = true;
        if (startWithComputer) Shell.Autostart = true;
    }

    public void PauseSync(string id, bool paused) => _node.PauseSync(id, paused);
    public Task RemoveSyncAsync(string id) => _node.RemoveSyncAsync(id);
    public void ClearSyncNotices(string id) => _node.ClearSyncNotices(id);

    public void OpenSyncTrash(string id)
    {
        if (_node.SyncTrashOf(id) is { } trash) Shell.Reveal(trash);
        else Notice = "Koš je prazan: na ovom računalu sinkronizacija još ništa nije obrisala ni zamijenila.";
    }

    // ---------- Prozorčići ----------

    // Zahtjevi s mreže čekaju u redu: novi nikad ne iskoči ispod prsta umjesto onoga koji se upravo čita.
    private void UpdateOverlay() => Overlay = _requests.FirstOrDefault() ?? _dialog;

    private void ShowDialog(object dialog) { _dialog = dialog; UpdateOverlay(); }
    public void CloseDialog() { _dialog = null; UpdateOverlay(); }
    /// <summary>Zatvara samo svoj dijalog, jer je korisnik u međuvremenu mogao otvoriti drugi.</summary>
    public void CloseDialog(object dialog) { if (_dialog == dialog) CloseDialog(); }

    private async Task ShowRequestAsync(object vm, Task until)
    {
        if (until.IsCompleted) return;
        _requests.Add(vm);
        UpdateOverlay();
        Shell.DemandAttention();
        await until;
        _requests.Remove(vm);
        UpdateOverlay();
    }

    private async Task ShowPairingAsync(PairingSession session)
    {
        await ShowRequestAsync(new PairingViewModel(session), Task.WhenAny(session.Completion, RejectedAsync(session)));
        if (!session.Incoming) return; // rezultat vlastitog zahtjeva javlja PairAsync
        if (!session.Completion.IsCompleted) return;
        Notice = await session.Completion switch
        {
            PairingOutcome.Paired => null,
            PairingOutcome.Failed => session.Error ?? $"Uparivanje s računalom {session.PeerName} nije uspjelo.",
            _ => $"Uparivanje s računalom {session.PeerName} je otkazano.",
        };
    }

    private static async Task RejectedAsync(PairingSession session)
    {
        if (await session.Decision) await session.Completion;
    }

    private Task ShowOfferAsync(IncomingOffer offer) => ShowRequestAsync(new OfferViewModel(this, offer), offer.Decision);

    [RelayCommand] private void OpenSettings() => ShowDialog(new SettingsViewModel(this));
    [RelayCommand] private void OpenManual() => ShowDialog(new ManualViewModel(this));
    [RelayCommand] private void OpenMacPrivacy() => Shell.OpenMacPrivacy();
    [RelayCommand] private void DismissNotice() => Notice = null;
    [RelayCommand] private void OpenReceiveFolder()
    {
        try
        {
            Directory.CreateDirectory(ReceiveFolder);
            Shell.Reveal(ReceiveFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Notice = "Mapa za primanje se ne može otvoriti: " + e.Message;
        }
    }

    [RelayCommand]
    private void ClearTransfers()
    {
        for (var i = Transfers.Count - 1; i >= 0; i--)
            if (!Transfers[i].Transfer.IsActive) Transfers.RemoveAt(i);
        OnPropertyChanged(nameof(HasTransfers));
    }

    public void Tell(string message) => Notice = message;

    public void AskQuit(Action quit) => ShowDialog(new QuitViewModel(this, quit));

    // ---------- Radnje ----------

    public Task AddManualAsync(string address) => _node.AddManualAsync(address);

    /// <summary>Vraća poruku o grešci ili null.</summary>
    public string? SaveSettings(string name, string folder, bool background, bool autostart, bool checkOnline)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Upiši ime računala.";
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".slanje-proba-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            _node.Settings.DeviceName = name;
            _node.Settings.ReceiveFolder = folder;
            _node.Settings.RunInBackground = background;
            _node.Settings.CheckOnline = checkOnline;
            if (Shell.CanAutostart) Shell.Autostart = autostart;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "U tu mapu se ne može pisati. Odaberi drugu.";
        }
        DeviceName = _node.Settings.DeviceName;
        ReceiveFolder = _node.Settings.ReceiveFolder;
        RefreshUpdate();
        return null;
    }

    public async Task<bool> PairAsync(DeviceViewModel device)
    {
        Notice = null;
        try
        {
            var outcome = await _node.PairAsync(device.Id);
            if (outcome == PairingOutcome.Rejected) Notice = $"Uparivanje s računalom {device.Name} je otkazano.";
            return outcome == PairingOutcome.Paired;
        }
        catch (PeerException e)
        {
            Notice = e.Message;
            return false;
        }
    }

    public async Task SendAsync(DeviceViewModel device, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (!device.IsOnline)
        {
            Notice = $"{device.Name} trenutačno nije dostupno.";
            return;
        }
        if (!device.IsTrusted && !await PairAsync(device)) return;
        _node.Send(device.Id, paths);
    }

    public void Forget(DeviceViewModel device) => _node.Forget(device.Id);
    public void SetAutoAccept(DeviceViewModel device, bool value) => SetAutoAccept(device.Id, value);
    public void SetAutoAccept(string id, bool value)
    {
        _node.Settings.Update(id, d => d with { AutoAccept = value });
        RefreshDevices();
    }

    // ---------- Vatrozid ----------

    private async Task CheckFirewallAsync()
    {
        if (_checkingFirewall || Environment.ProcessPath is not { } exe) return;
        _checkingFirewall = true;
        FirewallNeedsAction = await Task.Run(() => WindowsFirewall.Check(exe)) != FirewallState.Ok;
        _checkingFirewall = false;
    }

    [RelayCommand]
    private async Task AllowFirewallAsync()
    {
        FirewallBusy = true;
        var ok = await WindowsFirewall.RequestAllowAsync(Environment.ProcessPath!);
        FirewallBusy = false;
        await CheckFirewallAsync();
        if (!ok) Notice = "Vatrozid nije promijenjen. Bez dopuštenja druga računala ne mogu slati na ovo.";
    }
}
