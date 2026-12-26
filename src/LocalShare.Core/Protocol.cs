using System.Security.Cryptography;
using System.Text;

namespace LocalShare.Core;

/// <summary>NeedsLink (samo u odgovoru): "ja se na tebe ne mogu spojiti, otvori mi obrnute veze". Offer: verzija paketa nadogradnje koji se od nas može preuzeti.</summary>
public sealed record HelloDto(string Name, int Port, bool NeedsLink = false, string? Offer = null);
public sealed record ErrorDto(string Code);

public sealed record PairStartDto(byte[] Commitment, string Name);
public sealed record PairStartReply(string Session, byte[] Nonce, string Name);
public sealed record PairRevealDto(string Session, byte[] Nonce);
public sealed record PairSessionDto(string Session);
public sealed record PairConfirmReply(bool Accepted);

public sealed record FileEntry(string Path, long Size, DateTime ModifiedUtc);
public sealed record OfferDto(List<FileEntry> Files, List<string> Folders);
public sealed record OfferReply(string Transfer);
public sealed record TransferStateDto(string State);

public static class ErrorCodes
{
    public const string NotPaired = "not-paired";
    public const string Busy = "busy";
    public const string Rejected = "rejected";
    public const string NoAnswer = "no-answer";
    public const string BadRequest = "bad-request";
    public const string NoSpace = "no-space";
    public const string CannotWrite = "cannot-write";
    public const string BadChecksum = "bad-checksum";
    public const string Cancelled = "cancelled";
    public const string Gone = "gone";
    public const string Paused = "paused";
    public const string NotAllowed = "not-allowed";

    public static string Describe(string code, string peer) => code switch
    {
        NotPaired => $"{peer} više nije upareno s ovim računalom. Upari ih ponovno.",
        Busy => $"{peer} upravo rješava drugi zahtjev. Pokušaj ponovno za koji trenutak.",
        Rejected => $"{peer}: primanje je odbijeno.",
        NoAnswer => $"{peer}: nitko nije odgovorio na zahtjev.",
        NoSpace => $"{peer}: nema dovoljno slobodnog mjesta na disku.",
        CannotWrite => $"{peer} ne može pisati u mapu.",
        BadChecksum => "Kontrolni zbroj se ne slaže.",
        Cancelled => $"{peer}: prijenos je prekinut na tom računalu.",
        Gone => $"{peer} više ne zna za ovaj zahtjev.",
        Paused => $"Sinkronizacija je pauzirana na računalu {peer}.",
        NotAllowed => $"{peer} ne prima promjene u ovom smjeru.",
        _ => $"{peer} nije prihvatilo zahtjev ({code}).",
    };
}

/// <summary>
/// Kod za uparivanje. Pokretač prvo pošalje obvezu (hash svog slučajnog broja), pa tek nakon odgovora
/// otkrije broj. Zato napadač u sredini ne može namjestiti da oba računala pokažu isti kod.
/// </summary>
public static class PairingCode
{
    public const int NonceSize = 32;

    public static byte[] Commit(byte[] nonce) =>
        SHA256.HashData([.. "slanje-obveza-v1"u8, .. nonce]);

    public static string Compute(string initiatorId, string responderId, byte[] initiatorNonce, byte[] responderNonce)
    {
        var hash = SHA256.HashData([
            .. "slanje-kod-v1"u8,
            .. Encoding.ASCII.GetBytes(initiatorId), .. Encoding.ASCII.GetBytes(responderId),
            .. initiatorNonce, .. responderNonce]);
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash) % 1_000_000).ToString("D6");
    }
}

/// <summary>Greška s porukom koja je već namijenjena korisniku.</summary>
public sealed class PeerException(string message, string? code = null, Exception? inner = null) : Exception(message, inner)
{
    public string? Code { get; } = code;
}
