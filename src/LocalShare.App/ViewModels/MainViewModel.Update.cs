using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

public sealed partial class MainViewModel
{
    private AvailableUpdate? _update;
    private Version? _postponed;
    private double _updateProgress;

    /// <summary>Verzija koju nudimo ili null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUpdate), nameof(UpdateHeading))] public partial string? UpdateVersion { get; private set; }
    [ObservableProperty] public partial string? UpdateStatus { get; private set; }
    [ObservableProperty] public partial bool UpdateBusy { get; private set; }
    [ObservableProperty] public partial double UpdatePercent { get; private set; }
    public bool HasUpdate => UpdateVersion is not null;
    public string UpdateHeading => $"Dostupna je nova verzija {UpdateVersion}";

    private void RefreshUpdate()
    {
        if (UpdateBusy) return;
        _update = Shell.CanUpdate && _node.Update is { } u && u.Version != _postponed ? u : null;
        var from = _update switch
        {
            { Source: UpdateSource.Peer, PeerName: var peer } => $"Preuzet će se s računala {peer}. ",
            { Source: UpdateSource.GitHub } => "Preuzet će se s GitHuba. ",
            _ => "",
        };
        UpdateStatus = from + "LocalShare će se zatvoriti i odmah ponovno otvoriti; sve postavke ostaju.";
        UpdateVersion = _update?.Version.ToString(3);
    }

    [RelayCommand]
    private void PostponeUpdate()
    {
        _postponed = _update?.Version;
        RefreshUpdate();
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_update is not { } update || TransfersBlockUpdate()) return;
        Notice = null;
        UpdateBusy = true;
        UpdatePercent = _updateProgress = 0;
        try
        {
            UpdateStatus = update.Source switch
            {
                UpdateSource.Peer => $"Preuzimam s računala {update.PeerName}…",
                UpdateSource.GitHub => "Preuzimam s GitHuba…",
                _ => "Pripremam…",
            };
            var package = await Task.Run(() => _node.GetUpdateAsync(update, p => Volatile.Write(ref _updateProgress, p)));
            _updateProgress = 1;
            UpdateStatus = "Provjeravam i pripremam…";
            var restart = await Shell.PrepareUpdateAsync(package);
            if (!TransfersBlockUpdate()) await restart(); // prijenos je mogao početi dok se nadogradnja preuzimala
        }
        catch (Exception e) when (e is UpdateException or PeerException) { Notice = e.Message; }
        catch (OperationCanceledException) { } // program se gasi
        UpdateBusy = false;
        RefreshUpdate();
    }

    public bool ChecksOnline => _node.Settings.CheckOnline;
    public string Version => _node.Version.ToString(3);

    /// <summary>Provjera na zahtjev iz postavki. Vraća rečenicu za korisnika.</summary>
    public async Task<string> CheckForUpdateAsync()
    {
        try { await _node.CheckOnlineAsync(); }
        catch (UpdateException e) { return e.Message; }
        _postponed = null;
        RefreshUpdate();
        return HasUpdate ? UpdateHeading + "." : "Imaš najnoviju verziju.";
    }

    private bool TransfersBlockUpdate()
    {
        if (!HasActiveTransfers) return false;
        Notice = "Prijenos još traje. Ažuriraj kad završi.";
        return true;
    }
}
