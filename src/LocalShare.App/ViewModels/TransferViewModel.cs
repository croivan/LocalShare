using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.App.ViewModels;

/// <summary>Prijenos iz ovog pokretanja programa.</summary>
public sealed class TransferViewModel : ActivityViewModel
{
    private readonly Queue<(long Time, long Bytes)> _samples = [];

    public TransferViewModel(MainViewModel main, Transfer transfer) : base(main)
    {
        Transfer = transfer;
        Refresh();
    }

    public Transfer Transfer { get; }
    public override ActivityKind Kind => Transfer.Incoming ? ActivityKind.Received : ActivityKind.Sent;
    protected override string? SavedPath => Transfer.SavedPath;

    public void Refresh()
    {
        var t = Transfer;
        var state = t.State;
        Title = t.Title;
        Meta = (t.Incoming ? "Od: " : "Za: ") + t.PeerName;
        IsActive = t.IsActive;
        IsWaiting = state is TransferState.Preparing or TransferState.Waiting;
        IsFailed = state == TransferState.Failed;
        Icon = state is TransferState.Failed or TransferState.Cancelled ? IconKind.Failed : t.Incoming ? IconKind.Receive : IconKind.Send;
        CanOpen = t is { Incoming: true, State: TransferState.Completed };
        Percent = t.TotalBytes > 0 ? 100.0 * t.DoneBytes / t.TotalBytes : state == TransferState.Completed ? 100 : 0;
        Note = state switch
        {
            TransferState.Preparing => "Pripremam popis datoteka…",
            TransferState.Waiting => "Čekam da druga strana prihvati…",
            TransferState.Running => RunningText(),
            TransferState.Completed => null,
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

    protected override void OnCancel() => Transfer.Cancel();
}
