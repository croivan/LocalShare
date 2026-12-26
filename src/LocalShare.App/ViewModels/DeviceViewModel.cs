using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

public sealed partial class DeviceViewModel(MainViewModel main, string id) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial bool IsOnline { get; private set; }
    [ObservableProperty] public partial bool IsBlocked { get; private set; }
    [ObservableProperty] public partial bool IsTrusted { get; private set; }
    [ObservableProperty] public partial bool CanPair { get; private set; }
    [ObservableProperty] public partial bool CanSend { get; private set; }
    [ObservableProperty] public partial bool AutoAccept { get; private set; }
    [ObservableProperty] public partial bool IsDropTarget { get; set; }
    public string DropHint => IsTrusted ? "Pusti za slanje na" : "Pusti za uparivanje i slanje na";

    internal void Update(Peer? peer, TrustedDevice? trusted)
    {
        Name = peer?.Name ?? trusted?.Name ?? "";
        IsOnline = peer?.Status == PeerStatus.Online;
        IsBlocked = peer?.Status == PeerStatus.Blocked;
        IsTrusted = trusted is not null;
        AutoAccept = trusted?.AutoAccept ?? false;
        OnPropertyChanged(nameof(DropHint));
        CanPair = IsOnline && !IsTrusted;
        CanSend = IsOnline && IsTrusted;
        StatusText = (peer?.Status, IsTrusted) switch
        {
            (PeerStatus.Online, true) => "Spremno za slanje",
            (PeerStatus.Online, false) => "Još nije upareno",
            (PeerStatus.Blocked, _) when OperatingSystem.IsMacOS() => "Mac ga vidi, ali se ne može spojiti. Stavi istu verziju LocalSharea na oba računala. Ako ne pomogne, dopusti LocalShareu lokalnu mrežu u postavkama Maca.",
            (PeerStatus.Blocked, _) => "Vidim ga, ali se ne mogu spojiti. Stavi istu verziju LocalSharea na oba računala. Ako ne pomogne, klikni „Dopusti” na onom računalu.",
            (PeerStatus.Checking, _) => "Spajam se…",
            _ => "Nije na mreži",
        };
    }

    [RelayCommand] private Task PairAsync() => main.PairAsync(this);
    [RelayCommand] private void Forget() => main.Forget(this);
    [RelayCommand] private void ToggleAutoAccept() => main.SetAutoAccept(this, !AutoAccept);

    [RelayCommand]
    private async Task SendFilesAsync() => await main.SendAsync(this, await main.Shell.PickFilesAsync());

    [RelayCommand]
    private async Task SendFolderAsync() => await main.SendAsync(this, await main.Shell.PickFoldersAsync("Koju mapu želiš poslati?"));

    public Task DropAsync(IReadOnlyList<string> paths) => main.SendAsync(this, paths);
}
