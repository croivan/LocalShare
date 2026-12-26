using System.Text.Json.Serialization;

namespace LocalShare.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SyncDirection>))]
public enum SyncDirection
{
    /// <summary>Promjene idu u oba smjera.</summary>
    Both,
    /// <summary>Ovo računalo samo šalje.</summary>
    Send,
    /// <summary>Ovo računalo samo prima.</summary>
    Receive,
}

/// <summary>Jedna sinkronizirana mapa, kako je vidi ovo računalo. Druga strana ima svoj zapis s istim Id-om i obrnutim smjerom.</summary>
public sealed record SyncFolder(string Id, string Name, string PeerId, string Folder, SyncDirection Direction, bool Deletes, bool Paused = false, bool Ended = false)
{
    [JsonIgnore] public bool CanSend => Direction != SyncDirection.Receive;
    [JsonIgnore] public bool CanReceive => Direction != SyncDirection.Send;
    /// <summary>U dvosmjernoj sinkronizaciji brisanje se uvijek prenosi; inače bi se obrisano stalno vraćalo.</summary>
    [JsonIgnore] public bool SharesDeletes => Direction == SyncDirection.Both || Deletes;
    [JsonIgnore] public bool IsActive => !Paused && !Ended;

    public static SyncDirection Flip(SyncDirection d) => d switch
    {
        SyncDirection.Send => SyncDirection.Receive,
        SyncDirection.Receive => SyncDirection.Send,
        _ => SyncDirection.Both,
    };
}

public enum SyncState { Checking, UpToDate, Syncing, Waiting, Paused, Ended, Error }

/// <summary>Trenutačno stanje za prikaz. Nepromjenjivo, pa ga sučelje čita bez zaključavanja.</summary>
public sealed record SyncStatus(SyncState State, string? Message = null, long DoneBytes = 0, long TotalBytes = 0, DateTime? LastSync = null)
{
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>Druga strana želi postaviti sinkronizaciju mape s nama.</summary>
public sealed class SyncInvite(string peerId, string peerName, SyncInviteDto dto)
{
    private readonly TaskCompletionSource<string?> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string PeerId { get; } = peerId;
    public string PeerName { get; } = peerName;
    public string Name { get; } = Names.SafeSegments(dto.Name)?[0] ?? "Mapa";
    /// <summary>Smjer gledano s ovog računala.</summary>
    public SyncDirection Direction { get; } = SyncFolder.Flip(dto.Direction);
    public bool Deletes { get; } = dto.Deletes;

    /// <summary>Odabrana mapa, ili null ako je odbijeno ili je druga strana odustala.</summary>
    public Task<string?> Decision => _decision.Task;
    public void Accept(string folder) => _decision.TrySetResult(folder);
    public void Reject() => _decision.TrySetResult(null);
}

public sealed record SyncInviteDto(string Id, string Name, SyncDirection Direction, bool Deletes);

/// <summary>Hash je prazan za mapu. Base je zadnji sadržaj o kojem su se računala složila, ili null.</summary>
public sealed record SyncItemDto(string Path, long Size, string Hash, string? Base, DateTime ModifiedUtc);
public sealed record SyncCheckDto(List<SyncItemDto> Items);
/// <summary>Za svaku stavku: Same, Send ili kod greške. First je redni broj prve stavke u ovoj sinkronizaciji.</summary>
public sealed record SyncCheckReply(int First, List<string> Verdicts);
public sealed record SyncDeleteDto(List<SyncItemDto> Items);
public sealed record SyncDeleteReply(List<string> Verdicts);

internal static class SyncVerdict
{
    public const string Same = "same";
    public const string Send = "send";
    public const string Deleted = "deleted";
    public const string Kept = "kept";
    public const string BadName = "bad-name";
    public const string Locked = "locked";
    public const string TypeClash = "type-clash";
}
