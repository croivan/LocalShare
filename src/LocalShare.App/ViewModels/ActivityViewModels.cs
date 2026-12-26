using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

/// <summary>Redak u popisu aktivnosti: prijenos koji traje ili stavka iz povijesti.</summary>
public abstract partial class ActivityViewModel(MainViewModel main) : ObservableObject
{
    protected MainViewModel Main { get; } = main;
    public abstract ActivityKind Kind { get; }
    protected abstract string? SavedPath { get; }

    [ObservableProperty] public partial string Title { get; protected set; } = "";
    /// <summary>Drugi redak: s kim, koliko i kada.</summary>
    [ObservableProperty] public partial string Meta { get; protected set; } = "";
    /// <summary>Tijek ili razlog neuspjeha; uspjeh ga nema.</summary>
    [ObservableProperty] public partial string? Note { get; protected set; }
    [ObservableProperty] public partial string? Problems { get; protected set; }
    [ObservableProperty] public partial double Percent { get; protected set; }
    [ObservableProperty] public partial bool IsActive { get; protected set; }
    [ObservableProperty] public partial bool IsWaiting { get; protected set; }
    [ObservableProperty] public partial bool IsFailed { get; protected set; }
    [ObservableProperty] public partial IconKind Icon { get; protected set; }
    [ObservableProperty] public partial bool CanOpen { get; protected set; }

    protected virtual void OnCancel() { }
    [RelayCommand] private void Cancel() => OnCancel();
    [RelayCommand] private void Open() { if (SavedPath is { } p) Main.Shell.Reveal(p); }

    protected static string? List(IReadOnlyList<string> problems, int more) =>
        problems.Count == 0 ? null : string.Join("\n", problems) + (more > 0 ? $"\n…i još {more}" : "");
}

/// <summary>Završena stavka iz povijesti.</summary>
public sealed class HistoryViewModel : ActivityViewModel
{
    public HistoryViewModel(MainViewModel main, ActivityEntry entry) : base(main)
    {
        Entry = entry;
        Title = entry.Title;
        IsFailed = entry.State == TransferState.Failed;
        Icon = entry.State != TransferState.Completed ? IconKind.Failed : entry.IsSync ? IconKind.Sync : Kind == ActivityKind.Received ? IconKind.Receive : IconKind.Send;
        CanOpen = entry is { SavedPath: not null, State: TransferState.Completed, Kind: not ActivityKind.Sent };
        Problems = List(entry.Problems, entry.MoreProblems);
        Note = entry.State switch
        {
            TransferState.Failed => entry.Error ?? "Nije uspjelo",
            TransferState.Cancelled => "Prekinuto",
            _ when entry.DoneFiles < entry.TotalFiles => $"Dio nije {(Kind == ActivityKind.Received ? "stigao" : "poslan")} ({entry.DoneFiles} od {entry.TotalFiles})",
            _ => null,
        };
        RefreshTime();
    }

    public ActivityEntry Entry { get; }
    public override ActivityKind Kind => Entry.Kind;
    protected override string? SavedPath => Entry.SavedPath;

    /// <summary>„Danas” u ponoć postane „jučer”.</summary>
    public void RefreshTime()
    {
        var parts = new List<string> { Kind switch
        {
            ActivityKind.Sent => "Za: ",
            ActivityKind.Received => "Od: ",
            ActivityKind.SyncedOut => "Sinkronizirano na: ",
            _ => "Sinkronizirano s: ",
        } + Entry.PeerName };
        if (Entry is { State: TransferState.Completed, TotalFiles: > 0 }) parts.Add(Whole($"{Text.Files(Entry.TotalFiles)}, {Text.Size(Entry.Bytes)}"));
        if (Entry.Deleted > 0) parts.Add(Whole($"obrisano: {Entry.Deleted}"));
        parts.Add(Whole(Text.When(Entry.Time)));
        Meta = string.Join("  ·  ", parts);
    }

    /// <summary>Dio koji se u uskom prozoru prelama samo kao cjelina.</summary>
    private static string Whole(string s) => s.Replace(' ', '\u00A0');
}

public enum ActivityFilter { All, Sent, Received, Synced }

public sealed record ActivityChoice(ActivityFilter Filter, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Popis aktivnosti s odabranim filtrom. Redovi koji ostaju ne grade se iznova.</summary>
public sealed partial class ActivityListViewModel : ObservableObject
{
    private readonly Func<IEnumerable<ActivityViewModel>> _source;
    private readonly Action _clear;

    public ActivityListViewModel(Func<IEnumerable<ActivityViewModel>> source, Action clear, params IReadOnlyList<ActivityChoice> choices)
    {
        _source = source;
        _clear = clear;
        Choices = choices;
        Choice = choices[0];
    }

    public ObservableCollection<ActivityViewModel> Items { get; } = [];
    public IReadOnlyList<ActivityChoice> Choices { get; }
    [ObservableProperty] public partial ActivityChoice Choice { get; set; }
    public bool IsEmpty => Items.Count == 0;

    [RelayCommand] private void Clear() => _clear();

    partial void OnChoiceChanged(ActivityChoice value) => Refresh();

    public void Refresh()
    {
        Items.Become([.. _source().Where(a => Choice.Filter switch
        {
            ActivityFilter.Sent => a.Kind == ActivityKind.Sent,
            ActivityFilter.Received => a.Kind == ActivityKind.Received,
            ActivityFilter.Synced => a.Kind is ActivityKind.SyncedIn or ActivityKind.SyncedOut,
            _ => true,
        })]);
        OnPropertyChanged(nameof(IsEmpty));
    }
}

internal static class Collections
{
    /// <summary>Uskladi popis uz najmanje promjena, da se prikaz ne trza i ne gubi fokus.</summary>
    public static void Become<T>(this ObservableCollection<T> list, IReadOnlyList<T> wanted)
    {
        for (var i = list.Count - 1; i >= 0; i--)
            if (!wanted.Contains(list[i])) list.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = list.IndexOf(wanted[i]);
            if (at == i) continue;
            if (at < 0) list.Insert(i, wanted[i]);
            else list.Move(at, i);
        }
    }
}
