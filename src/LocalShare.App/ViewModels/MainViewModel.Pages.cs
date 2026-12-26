using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

public enum Page { Overview, Devices, Transfers, Syncs }

/// <summary>Nešto što čeka korisnika. Jednak zapis znači istu karticu.</summary>
public sealed record AttentionItem(IconKind Icon, string Heading, string Text, string ActionText, ICommand Action);

// Pregled: brojke na vrhu, aktivnost i ono što čeka korisnika.
public sealed partial class MainViewModel
{
    private readonly List<HistoryViewModel> _history = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsDevices), nameof(IsTransfers), nameof(IsSyncs), nameof(PageTitle), nameof(PageHint))]
    public partial Page Page { get; private set; }
    public bool IsOverview => Page == Page.Overview;
    public bool IsDevices => Page == Page.Devices;
    public bool IsTransfers => Page == Page.Transfers;
    public bool IsSyncs => Page == Page.Syncs;
    public string PageTitle => Page switch { Page.Devices => "Računala", Page.Transfers => "Prijenosi", Page.Syncs => "Sinkronizacija", _ => "Pregled" };
    public string PageHint => Page switch
    {
        Page.Devices => "Povuci datoteke na računalo kojem ih želiš poslati.",
        Page.Transfers => "Što je poslano i primljeno.",
        Page.Syncs => "Što staviš u ove mape samo se prenosi na drugo računalo.",
        _ => "Povuci datoteke bilo gdje u prozor i poslat će se.",
    };
    [RelayCommand] private void Go(Page page) => Page = page;

    [ObservableProperty] public partial string DevicesSummary { get; private set; } = "Tražim…";
    [ObservableProperty] public partial string SyncSummary { get; private set; } = "Nije postavljena";
    [ObservableProperty] public partial string LastTransferSummary { get; private set; } = "Još nijedan";
    [ObservableProperty] public partial string VersionSummary { get; private set; } = "";

    public ActivityListViewModel Recent => field ??= new(AllActivity, () => _node.Activity.Remove(_ => true),
        new(ActivityFilter.All, "Sve aktivnosti"), new(ActivityFilter.Sent, "Poslano"), new(ActivityFilter.Received, "Primljeno"), new(ActivityFilter.Synced, "Sinkronizirano"));
    public ActivityListViewModel TransferList => field ??= new(() => AllActivity().Where(a => a.Kind is ActivityKind.Sent or ActivityKind.Received), () => _node.Activity.Remove(e => !e.IsSync),
        new(ActivityFilter.All, "Svi prijenosi"), new(ActivityFilter.Sent, "Poslano"), new(ActivityFilter.Received, "Primljeno"));

    public ObservableCollection<AttentionItem> Attention { get; } = [];
    public int AttentionCount => Attention.Count + (HasUpdate ? 1 : 0);
    public bool HasAttention => AttentionCount > 0;
    /// <summary>Prvo pokretanje: nema ni računala ni povijesti.</summary>
    public bool IsNew => !HasDevices && _history.Count == 0;

    private IEnumerable<ActivityViewModel> AllActivity() => Transfers.Where(t => t.IsActive).Concat<ActivityViewModel>(_history);

    private void RefreshActivity()
    {
        foreach (var t in Transfers) if (t.IsActive) t.Refresh();
        var next = _node.Activity.Entries.Select(e => _history.Find(h => ReferenceEquals(h.Entry, e)) ?? new HistoryViewModel(this, e)).ToList();
        _history.Clear();
        _history.AddRange(next);
        Recent.Refresh();
        TransferList.Refresh();
        RefreshSummary();
    }

    private void RefreshSummary()
    {
        var online = Devices.Where(d => d.IsOnline).ToList();
        DevicesSummary = online.Count switch
        {
            0 => HasDevices ? "Nijedno računalo" : "Tražim…",
            1 => online[0].Name,
            var n => Text.Plural(n, "računalo", "računala", "računala"),
        };
        var states = Syncs.Select(s => s.State).ToHashSet();
        SyncSummary = states.Count == 0 ? "Nije postavljena"
            : states.Contains(SyncState.Error) || states.Contains(SyncState.Ended) ? "Treba pažnju"
            : states.Contains(SyncState.Syncing) ? "U tijeku"
            : states.Contains(SyncState.Checking) ? "Provjeravam…"
            : states.Contains(SyncState.Waiting) ? "Čeka računalo"
            : states.Contains(SyncState.UpToDate) ? "Usklađeno" : "Pauzirana";
        var last = _history.FirstOrDefault(h => !h.Entry.IsSync)?.Entry.Time;
        LastTransferSummary = HasActiveTransfers ? "U tijeku" : last is { } t ? Text.Capital(Text.When(t)) : "Još nijedan";
        VersionSummary = HasUpdate ? $"Dostupna {UpdateVersion}" : Version;
        RefreshAttention();
    }

    private void RefreshAttention()
    {
        var items = new List<AttentionItem>();
        if (LocalNetworkBlocked)
            items.Add(new(IconKind.Shield, "macOS ne dopušta pristup lokalnoj mreži",
                "U postavkama pod Privatnost i sigurnost → Lokalna mreža uključi LocalShare. Ako je već uključen, isključi ga i ponovno uključi, pa ponovno pokreni LocalShare.", "Otvori postavke", OpenMacPrivacyCommand));
        if (FirewallNeedsAction)
            items.Add(new(IconKind.Shield, "Vatrozid ne pušta druga računala",
                "Klikni „Dopusti” i potvrdi pitanje sustava Windows. Vrijedi samo za LocalShare i samo za računala u tvojoj mreži.", "Dopusti", AllowFirewallCommand));
        foreach (var d in Devices.Where(d => d.CanPair))
            items.Add(new(IconKind.Computer, d.Name, "Upari ga jednom i možete si slati datoteke.", "Upari", d.PairCommand));
        foreach (var s in Syncs.Where(s => s.IsError || s.IsEnded))
            items.Add(new(IconKind.Sync, $"Mapa „{s.Name}” se ne sinkronizira", s.Status, "Pogledaj", ShowSyncsCommand));
        foreach (var s in Syncs.Where(s => s.Notices is not null))
            items.Add(new(IconKind.Sync, $"Mapa „{s.Name}” ima dvije verzije iste datoteke", "Promijenjena je na oba računala. Obje verzije su sačuvane.", "Pogledaj", ShowSyncsCommand));
        Attention.Become(items);
        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(HasAttention));
        OnPropertyChanged(nameof(IsNew));
    }

    [RelayCommand] private void ShowSyncs() => Page = Page.Syncs;
    [RelayCommand] private void OpenHelp() => ShowDialog(new HelpViewModel(this));

    // ---------- Slanje s vrha prozora ----------

    [RelayCommand] private Task SendFilesAsync() => SendPickedAsync(Shell.PickFilesAsync);
    [RelayCommand] private Task SendFolderAsync() => SendPickedAsync(() => Shell.PickFoldersAsync("Koju mapu želiš poslati?"));

    /// <summary>Prvo što, pa kome; ako je dostupno samo jedno računalo, nema se što pitati.</summary>
    private async Task SendPickedAsync(Func<Task<IReadOnlyList<string>>> pick)
    {
        Notice = null;
        if (!Devices.Any(d => d.IsOnline))
        {
            Notice = "Nijedno računalo trenutačno nije na mreži. Otvori LocalShare na drugom računalu pa pokušaj ponovno.";
            return;
        }
        var paths = await pick();
        if (paths.Count > 0) await SendToAnyAsync(paths);
    }

    internal async Task SendToAnyAsync(IReadOnlyList<string> paths)
    {
        var trusted = Devices.Where(d => d.CanSend).ToList();
        var targets = trusted.Count > 0 ? trusted : [.. Devices.Where(d => d.IsOnline)];
        if (targets.Count > 1) ShowDialog(new ChooseDeviceViewModel(this, targets, paths));
        else if (targets.Count == 1) await SendAsync(targets[0], paths);
        else Notice = "Računalo se u međuvremenu isključilo s mreže.";
    }
}
