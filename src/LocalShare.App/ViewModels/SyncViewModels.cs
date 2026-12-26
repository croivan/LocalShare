using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

/// <summary>Kartica jedne sinkronizirane mape.</summary>
public sealed partial class SyncViewModel(MainViewModel main, string id) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string Route { get; private set; } = "";
    [ObservableProperty] public partial string Folder { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial string? Details { get; private set; }
    [ObservableProperty] public partial string? Notices { get; private set; }
    [ObservableProperty] public partial SyncState State { get; private set; }
    [ObservableProperty] public partial bool IsError { get; private set; }
    [ObservableProperty] public partial bool IsSyncing { get; private set; }
    [ObservableProperty] public partial bool HasProgress { get; private set; }
    [ObservableProperty] public partial double Percent { get; private set; }
    [ObservableProperty] public partial bool IsEnded { get; private set; }
    [ObservableProperty] public partial string PauseText { get; private set; } = "Pauziraj";
    private bool _paused;

    internal void Update(SyncFolder config, string peer, SyncStatus status, IReadOnlyList<string> notices)
    {
        Name = config.Name;
        Folder = config.Folder;
        Route = config.Direction switch
        {
            SyncDirection.Both => $"↔  {peer}",
            SyncDirection.Send => $"→  šalje na {peer}",
            _ => $"←  prima s {peer}",
        };
        _paused = config.Paused;
        PauseText = _paused ? "Nastavi" : "Pauziraj";
        State = status.State;
        IsEnded = status.State == SyncState.Ended;
        IsError = status.State == SyncState.Error;
        IsSyncing = status.State == SyncState.Syncing;
        HasProgress = IsSyncing && status.TotalBytes > 0;
        Percent = status.TotalBytes > 0 ? 100.0 * status.DoneBytes / status.TotalBytes : 0;
        Status = status.State switch
        {
            SyncState.Checking => "Provjeravam promjene…",
            SyncState.UpToDate => "Sve je usklađeno" + (status.LastSync is { } t ? $" · zadnja promjena {Text.When(t)}" : ""),
            SyncState.Syncing when status.TotalBytes > 0 => $"{status.Message} · {Text.Size(status.DoneBytes)} od {Text.Size(status.TotalBytes)}",
            SyncState.Syncing => status.Message ?? "Sinkroniziram…",
            SyncState.Paused => "Pauzirano",
            _ => status.Message ?? "",
        };
        Details = status.Problems.Count == 0 ? null
            : string.Join("\n", status.Problems.Take(4)) + (status.Problems.Count > 4 ? $"\n…i još {status.Problems.Count - 4}" : "");
        Notices = notices.Count == 0 ? null : string.Join("\n", notices);
    }

    [RelayCommand] private void Open() => main.Shell.Reveal(Folder);
    [RelayCommand] private void OpenTrash() => main.OpenSyncTrash(Id);
    [RelayCommand] private void TogglePause() => main.PauseSync(Id, !_paused);
    [RelayCommand] private Task RemoveAsync() => main.RemoveSyncAsync(Id);
    [RelayCommand] private void DismissNotices() => main.ClearSyncNotices(Id);
}

public sealed record DeviceChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Postavljanje nove sinkronizacije na ovom računalu.</summary>
public sealed partial class SyncSetupViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly CancellationTokenSource _cancel = new();

    public SyncSetupViewModel(MainViewModel main, IReadOnlyList<DeviceChoice> devices)
    {
        _main = main;
        Devices = devices;
        Device = devices.Count > 0 ? devices[0] : null;
        StartWithComputer = main.Shell.CanAutostart;
    }

    public IReadOnlyList<DeviceChoice> Devices { get; }
    public bool HasDevices => Devices.Count > 0;
    public bool CanAutostart => _main.Shell.CanAutostart;
    public string BackgroundHint => MainViewModel.BackgroundHint;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SendText), nameof(ReceiveText), nameof(WaitText))] public partial DeviceChoice? Device { get; set; }
    [ObservableProperty] public partial string? Folder { get; private set; }
    [ObservableProperty] public partial bool IsBoth { get; set; } = true;
    [ObservableProperty] public partial bool IsSend { get; set; }
    [ObservableProperty] public partial bool IsReceive { get; set; }
    [ObservableProperty] public partial bool Deletes { get; set; }
    [ObservableProperty] public partial bool StartWithComputer { get; set; }
    [ObservableProperty] public partial bool IsWaiting { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public string SendText => $"Samo ovo računalo šalje na {Device?.Name}";
    public string ReceiveText => $"Samo {Device?.Name} šalje na ovo računalo";
    public string WaitText => $"Čekam da na računalu {Device?.Name} odabereš mapu i potvrdiš…";

    [RelayCommand]
    private async Task PickFolderAsync()
    {
        if (await _main.Shell.PickFoldersAsync("Koju mapu želiš sinkronizirati?") is [var folder, ..]) SetFolder(folder);
    }

    internal void SetFolder(string folder) => (Folder, Error) = (folder, _main.CheckSyncFolder(folder));

    [RelayCommand]
    private async Task CreateAsync()
    {
        Error = Device is null ? "Odaberi računalo." : Folder is null ? "Odaberi mapu." : _main.CheckSyncFolder(Folder);
        if (Error is not null) return;
        IsWaiting = true;
        try
        {
            await _main.CreateSyncAsync(Device!.Id, Folder!, IsBoth ? SyncDirection.Both : IsSend ? SyncDirection.Send : SyncDirection.Receive,
                Deletes, StartWithComputer, _cancel.Token);
            _main.CloseDialog(this);
        }
        catch (PeerException e) { Error = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error = "Mapa se ne može pripremiti: " + e.Message; }
        catch (OperationCanceledException) { }
        IsWaiting = false;
    }

    [RelayCommand]
    private void Close()
    {
        _cancel.Cancel();
        _main.CloseDialog(this);
    }
}

/// <summary>Druga strana predlaže sinkronizaciju; ovdje se bira mapa.</summary>
public sealed partial class SyncInviteViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly SyncInvite _invite;

    public SyncInviteViewModel(MainViewModel main, SyncInvite invite)
    {
        _main = main;
        _invite = invite;
        StartWithComputer = main.Shell.CanAutostart;
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "LocalShare");
        Folder = Enumerable.Range(1, 100).Select(n => Path.Combine(home, Names.Numbered(invite.Name, n, isFolder: true))).First(p => !Directory.Exists(p));
    }

    public string Heading => $"{_invite.PeerName} želi sinkronizirati mapu";
    public string Name => _invite.Name;
    public string Explanation => _invite.Direction switch
    {
        SyncDirection.Both => "Promjene idu u oba smjera, uključujući brisanje.",
        SyncDirection.Send => $"Samo ovo računalo šalje na {_invite.PeerName}." + DeletesText,
        _ => $"Ovo računalo samo prima s {_invite.PeerName}." + DeletesText,
    };
    private string DeletesText => _invite.Deletes ? " Prenosi se i brisanje." : " Brisanje se ne prenosi.";
    public bool CanAutostart => _main.Shell.CanAutostart;
    public string BackgroundHint => MainViewModel.BackgroundHint;

    [ObservableProperty] public partial string Folder { get; private set; }
    [ObservableProperty] public partial string? Note { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool StartWithComputer { get; set; }

    [RelayCommand]
    private async Task PickFolderAsync()
    {
        if (await _main.Shell.PickFoldersAsync("U koju mapu na ovom računalu?") is [var folder, ..]) SetFolder(folder);
    }

    internal void SetFolder(string folder)
    {
        Folder = folder;
        Error = _main.CheckSyncFolder(folder);
        Note = Error is null && Directory.EnumerateFileSystemEntries(folder).Any() ? "Mapa nije prazna. Njezin sadržaj ostaje i spaja se s dolaznim." : null;
    }

    [RelayCommand]
    private void Accept()
    {
        Error = _main.CheckSyncFolder(Folder);
        if (Error is not null) return;
        _main.PrepareBackground(StartWithComputer);
        _invite.Accept(Folder);
    }

    [RelayCommand] private void Reject() => _invite.Reject();
}
