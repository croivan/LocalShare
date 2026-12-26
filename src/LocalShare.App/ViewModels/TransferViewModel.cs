using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

public sealed partial class TransferViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Queue<(long Time, long Bytes)> _samples = [];

    public TransferViewModel(MainViewModel main, Transfer transfer)
    {
        _main = main;
        Transfer = transfer;
        Refresh();
    }

    public Transfer Transfer { get; }
    public string Direction => (Transfer.Incoming ? "Od: " : "Za: ") + Transfer.PeerName;

    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial string? Problems { get; private set; }
    [ObservableProperty] public partial double Percent { get; private set; }
    [ObservableProperty] public partial bool IsActive { get; private set; }
    [ObservableProperty] public partial bool IsWaiting { get; private set; }
    [ObservableProperty] public partial bool IsFailed { get; private set; }
    [ObservableProperty] public partial IconKind Icon { get; private set; }
    [ObservableProperty] public partial bool CanOpen { get; private set; }

    public void Refresh()
    {
        var t = Transfer;
        var state = t.State;
        Title = t.Title;
        IsActive = t.IsActive;
        IsWaiting = state is TransferState.Preparing or TransferState.Waiting;
        IsFailed = state == TransferState.Failed;
        Icon = state switch
        {
            TransferState.Completed => IconKind.Done,
            TransferState.Failed or TransferState.Cancelled => IconKind.Failed,
            _ => t.Incoming ? IconKind.Receive : IconKind.Send,
        };
        CanOpen = t is { Incoming: true, State: TransferState.Completed };
        Percent = t.TotalBytes > 0 ? 100.0 * t.DoneBytes / t.TotalBytes : state == TransferState.Completed ? 100 : 0;
        if (!IsActive && t.Problems is { Count: > 0 } problems)
            Problems = string.Join("\n", problems.Take(5)) + (problems.Count > 5 ? $"\n…i još {problems.Count - 5}" : "");
        Status = state switch
        {
            TransferState.Preparing => "Pripremam popis datoteka…",
            TransferState.Waiting => "Čekam da druga strana prihvati…",
            TransferState.Running => RunningText(),
            TransferState.Completed when Problems is not null => $"Gotovo, ali dio nije {(t.Incoming ? "stigao" : "poslan")} ({t.DoneFiles} od {t.TotalFiles})",
            TransferState.Completed => t.TotalFiles == 0 ? "Gotovo" : $"Gotovo · {Text.Files(t.TotalFiles)}, {Text.Size(t.TotalBytes)}",
            TransferState.Cancelled => "Prekinuto",
            _ => t.Error ?? "Nije uspjelo",
        };
    }

    private string RunningText()
    {
        var now = Environment.TickCount64;
        var done = Transfer.DoneBytes;
        _samples.Enqueue((now, done));
        while (_samples.Count > 2 && now - _samples.Peek().Time > 4000) _samples.Dequeue();
        var (time, bytes) = _samples.Peek();
        var progress = $"{Text.Size(done)} od {Text.Size(Transfer.TotalBytes)}";
        if (now - time < 700) return progress;
        var speed = (done - bytes) * 1000.0 / (now - time);
        return speed < 1 ? progress + " · čekam mrežu…" : $"{progress} · {Text.Size(speed)}/s · {Text.Remaining((Transfer.TotalBytes - done) / speed)}";
    }

    [RelayCommand] private void Cancel() => Transfer.Cancel();
    [RelayCommand] private void Open() { if (Transfer.SavedPath is { } p) _main.Shell.Reveal(p); }
}
