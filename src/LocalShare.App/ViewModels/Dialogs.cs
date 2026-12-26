using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

public sealed partial class PairingViewModel(PairingSession session) : ObservableObject
{
    public string PeerName => session.PeerName;
    public string Code => session.Code[..3] + " " + session.Code[3..];
    [ObservableProperty] public partial bool IsWaiting { get; private set; }

    [RelayCommand] private void Confirm() { IsWaiting = true; session.Confirm(); }
    [RelayCommand] private void Reject() => session.Reject();
}

public sealed partial class OfferViewModel(MainViewModel main, IncomingOffer offer) : ObservableObject
{
    public string Heading => $"{offer.PeerName} ti šalje";
    public string Title => offer.Title;
    public string Details => offer.FileCount == 0 ? "Prazna mapa" : $"{Text.Files(offer.FileCount)} · {Text.Size(offer.TotalBytes)}";
    public string Destination => "Sprema se u: " + main.ReceiveFolder;
    [ObservableProperty] public partial bool Always { get; set; }

    [RelayCommand]
    private void Accept()
    {
        if (Always) main.SetAutoAccept(offer.PeerId, true);
        offer.Accept();
    }

    [RelayCommand] private void Reject() => offer.Reject();
}

public sealed partial class SettingsViewModel(MainViewModel main) : ObservableObject
{
    [ObservableProperty] public partial string Name { get; set; } = main.DeviceName;
    [ObservableProperty] public partial string Folder { get; private set; } = main.ReceiveFolder;
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool Background { get; set; } = main.RunsInBackground;
    [ObservableProperty] public partial bool Autostart { get; set; } = main.Shell.Autostart;
    public bool CanAutostart => main.Shell.CanAutostart;
    public string Version => "Verzija " + main.Version;
    [ObservableProperty] public partial bool CheckOnline { get; set; } = main.ChecksOnline;
    [ObservableProperty] public partial string? UpdateResult { get; private set; }

    [RelayCommand]
    private async Task CheckNowAsync()
    {
        UpdateResult = "Provjeravam…";
        UpdateResult = await main.CheckForUpdateAsync();
    }

    [RelayCommand]
    private async Task ChangeFolderAsync()
    {
        if (await main.Shell.PickFoldersAsync("Kamo spremati primljene datoteke?") is [var folder, ..]) Folder = folder;
    }

    [RelayCommand]
    private void Save()
    {
        Error = main.SaveSettings(Name, Folder, Background, Autostart, CheckOnline);
        if (Error is null) main.CloseDialog();
    }

    [RelayCommand] private void Close() => main.CloseDialog();
}

public sealed partial class ManualViewModel(MainViewModel main) : ObservableObject
{
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }
    public string MyAddress => main.AddressText;

    [RelayCommand]
    private async Task AddAsync()
    {
        Error = null;
        try
        {
            await main.AddManualAsync(Address);
            main.CloseDialog();
        }
        catch (PeerException e)
        {
            Error = e.Message;
        }
    }

    [RelayCommand] private void Close() => main.CloseDialog();
}

public sealed partial class QuitViewModel(MainViewModel main, Action quit) : ObservableObject
{
    [RelayCommand] private void Quit() => quit();
    [RelayCommand] private void Close() => main.CloseDialog();
}

/// <summary>Odabrane datoteke, a dostupnih računala je više.</summary>
public sealed partial class ChooseDeviceViewModel(MainViewModel main, IReadOnlyList<DeviceViewModel> devices, IReadOnlyList<string> paths) : ObservableObject
{
    public IReadOnlyList<DeviceViewModel> Devices { get; } = devices;

    [RelayCommand]
    private Task ChooseAsync(DeviceViewModel device)
    {
        main.CloseDialog(this);
        return main.SendAsync(device, paths);
    }

    [RelayCommand] private void Close() => main.CloseDialog();
}

public sealed partial class HelpViewModel(MainViewModel main) : ObservableObject
{
    [RelayCommand] private void OpenGuide() => main.Shell.OpenWeb(Updater.Repository + "/blob/main/README.hr.md");
    [RelayCommand] private void Close() => main.CloseDialog();
}
