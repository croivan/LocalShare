namespace LocalShare.Core;

public enum PairingOutcome { Paired, Rejected, Failed }

/// <summary>Jedno uparivanje u tijeku. Sučelje prikaže <see cref="Code"/> i pozove Confirm ili Reject.</summary>
public sealed class PairingSession(string peerId, string peerName, string code, bool incoming)
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<PairingOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string PeerId { get; } = peerId;
    public string PeerName { get; } = peerName;
    public string Code { get; } = code;
    public bool Incoming { get; } = incoming;

    public Task<bool> Decision => _decision.Task;
    public Task<PairingOutcome> Completion => _completion.Task;
    public string? Error { get; private set; }

    public void Confirm() => _decision.TrySetResult(true);
    public void Reject() => _decision.TrySetResult(false);

    internal void Complete(PairingOutcome outcome, string? error = null)
    {
        Error ??= error;
        _decision.TrySetResult(false);
        _completion.TrySetResult(outcome);
    }
}

/// <summary>Netko nam želi poslati datoteke i čeka odgovor.</summary>
public sealed class IncomingOffer(string peerId, string peerName, OfferDto offer)
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string PeerId { get; } = peerId;
    public string PeerName { get; } = peerName;
    public string Title { get; } = TransferTitle.For(offer);
    public int FileCount { get; } = offer.Files.Count;
    public long TotalBytes { get; } = offer.Files.Sum(f => f.Size);

    /// <summary>Završava kad je odluka donesena ili kad pošiljatelj odustane.</summary>
    public Task<bool> Decision => _decision.Task;
    public void Accept() => _decision.TrySetResult(true);
    public void Reject() => _decision.TrySetResult(false);
}

public static class TransferTitle
{
    public static string For(OfferDto offer)
    {
        var roots = offer.Files.Select(f => f.Path).Concat(offer.Folders)
            .Select(p => p.Split('/')[0]).Distinct().Take(3).ToList();
        return roots.Count switch
        {
            0 => "Prazno",
            1 => roots[0],
            2 => $"{roots[0]}, {roots[1]}",
            _ => $"{roots[0]}, {roots[1]} i još…",
        };
    }
}

public enum TransferState { Preparing, Waiting, Running, Completed, Failed, Cancelled }

/// <summary>Stanje jednog prijenosa. Sučelje ga povremeno čita; brojači su sigurni za više dretvi.</summary>
public sealed class Transfer
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cancel = new();
    private long _doneBytes;
    private long _lastActivity = Environment.TickCount64;
    private int _doneFiles;

    internal Transfer(string peerId, string peerName, bool incoming, string title)
    {
        PeerId = peerId;
        PeerName = peerName;
        Incoming = incoming;
        Title = title;
    }

    public string PeerId { get; }
    public string PeerName { get; }
    public bool Incoming { get; }
    public string Title { get; internal set; }
    public long TotalBytes { get; internal set; }
    public int TotalFiles { get; internal set; }
    public long DoneBytes => Interlocked.Read(ref _doneBytes);
    public int DoneFiles => Volatile.Read(ref _doneFiles);
    public TransferState State { get; private set; } = TransferState.Preparing;
    public string? Error { get; private set; }

    /// <summary>Što nije stiglo i zašto. Prijenos može završiti i s preskočenim datotekama.</summary>
    public IReadOnlyList<string> Problems { get { lock (_lock) return [.. _problems]; } }
    private readonly List<string> _problems = [];

    /// <summary>Kod primanja: datoteka ili mapa koju treba pokazati korisniku.</summary>
    public string? SavedPath { get; internal set; }

    public bool IsActive => State is TransferState.Preparing or TransferState.Waiting or TransferState.Running;
    internal CancellationToken Token => _cancel.Token;
    /// <summary>Jednom, kad je stanje konačno.</summary>
    internal Action<Transfer>? Finished { get; set; }
    internal long IdleMs => Environment.TickCount64 - Interlocked.Read(ref _lastActivity);

    public void Cancel()
    {
        if (Finish(TransferState.Cancelled)) _cancel.Cancel();
    }

    internal void AddBytes(long n)
    {
        Interlocked.Add(ref _doneBytes, n);
        Touch();
    }

    internal void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
    internal void MarkStale(long ms) => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64 - ms);
    internal void FileDone() => Interlocked.Increment(ref _doneFiles);
    internal void AddProblem(string text) { lock (_lock) _problems.Add(text); }

    internal bool Advance(TransferState state)
    {
        lock (_lock)
        {
            if (!IsActive) return false;
            State = state;
            Touch();
            return true;
        }
    }

    /// <summary>Prvo konačno stanje pobjeđuje, kasniji pozivi ga ne mijenjaju.</summary>
    internal bool Finish(TransferState state, string? error = null)
    {
        lock (_lock)
        {
            if (!IsActive) return false;
            Error = error;
            State = state;
        }
        Finished?.Invoke(this);
        return true;
    }

    internal void Fail(string error)
    {
        if (Finish(TransferState.Failed, error)) _cancel.Cancel();
    }
}
