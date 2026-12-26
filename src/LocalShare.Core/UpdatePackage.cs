using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalShare.Core;

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Paket nadogradnje: jedna datoteka s izdanjima za sve sustave. Popis (verzija, veličine, SHA-256) potpisan je ključem
/// izdavača, pa nije važno tko je paket donio: drugo računalo ga ne može izmijeniti ni podmetnuti svoj.
/// Zapis: oznaka, duljina popisa, popis, duljina potpisa, potpis, pa izdanja redom.
/// </summary>
public sealed partial class UpdatePackage
{
    public const string FileName = "LocalShare.nadogradnja";
    /// <summary>Javni ključ izdavača. Privatni je samo na računalu na kojem se slažu izdanja (vidi README).</summary>
    internal const string PublisherKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEKxZS9FX/iS28mHI+sr6r1rQdYDx23EMMH11PJZBuM+5gvqMFKF8nyvMuMXWTiPuNffEbKvwCMiJeSV6eHhTf0Q==";

    private static ReadOnlySpan<byte> Magic => "LOCSHR-1"u8;
    private const int MaxManifest = 64 * 1024;

    private sealed record Part(string Rid, long Size, string Sha256);
    private sealed record Manifest(string Version, List<Part> Parts);

    private readonly List<Part> _parts;
    private readonly long _start;

    private UpdatePackage(string path, Version version, List<Part> parts, long start) => (File, Version, _parts, _start) = (path, version, parts, start);

    public string File { get; }
    public Version Version { get; }

    /// <summary>Izdanje za ovo računalo.</summary>
    public static string CurrentRid { get; } = OperatingSystem.IsWindows() ? "win-x64"
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";

    public bool Supports(string rid) => _parts.Exists(p => p.Rid == rid);

    /// <summary>Prihvaća samo "1.2.3". Version.TryParse propušta i "1.2", a takvu verziju kasnije nije moguće ispisati.</summary>
    internal static Version? ParseVersion(string? text) => text is not null && VersionPattern().IsMatch(text) ? Version.Parse(text) : null;

    [GeneratedRegex(@"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z")]
    private static partial Regex VersionPattern();

    /// <summary>Otvara paket i provjerava potpis. Sadržaj se provjerava pri raspakiravanju.</summary>
    public static UpdatePackage Open(string path, string? publicKey = null)
    {
        try
        {
            using var file = OpenRead(path);
            Span<byte> head = stackalloc byte[12];
            file.ReadExactly(head);
            var length = BinaryPrimitives.ReadInt32LittleEndian(head[8..]);
            if (!head[..8].SequenceEqual(Magic) || length is <= 0 or > MaxManifest) throw Invalid();
            var manifest = new byte[length];
            file.ReadExactly(manifest);
            file.ReadExactly(head[..4]);
            var signatureLength = BinaryPrimitives.ReadInt32LittleEndian(head);
            if (signatureLength is <= 0 or > 1024) throw Invalid();
            var signature = new byte[signatureLength];
            file.ReadExactly(signature);

            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey ?? PublisherKey), out _);
            if (!key.VerifyData(Signed(manifest), signature, HashAlgorithmName.SHA256)) throw new UpdateException("Nadogradnja nema ispravan potpis, pa je nisam prihvatio.");

            // Odavde nadalje sadržaj je naš.
            var m = JsonSerializer.Deserialize<Manifest>(manifest) ?? throw Invalid();
            var start = file.Position;
            if (ParseVersion(m.Version) is not { } version || m.Parts.Any(p => p.Size <= 0) || start + m.Parts.Sum(p => p.Size) != file.Length) throw Invalid();
            return new UpdatePackage(path, version, m.Parts, start);
        }
        catch (Exception e) when (e is EndOfStreamException or JsonException or CryptographicException or FormatException) { throw Invalid(e); }
    }

    /// <summary>Zapisuje izdanje za jedan sustav u datoteku; ako se zbroj ne slaže, datoteka ne ostaje.</summary>
    public async Task ExtractAsync(string rid, string target, CancellationToken ct = default)
    {
        var part = _parts.Find(p => p.Rid == rid) ?? throw new UpdateException("Ova nadogradnja nema izdanje za ovo računalo.");
        await using var file = OpenRead(File);
        file.Position = _start + _parts.TakeWhile(p => p != part).Sum(p => p.Size);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var ok = false;
        try
        {
            await using (var output = System.IO.File.Create(target))
            {
                var buffer = new byte[1 << 20];
                for (var left = part.Size; left > 0;)
                {
                    var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                    if (n == 0) throw Invalid();
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    left -= n;
                }
            }
            ok = Convert.ToHexStringLower(hash.GetHashAndReset()) == part.Sha256;
            if (!ok) throw Invalid();
        }
        finally
        {
            if (!ok) IncomingFile.TryDelete(target);
        }
    }

    /// <summary>Slaže paket. Koristi ga samo alat za izdavanje i testovi.</summary>
    public static void Create(string target, Version version, IReadOnlyList<(string Rid, string File)> parts, ECDsa key)
    {
        var list = parts.Select(p =>
        {
            using var f = System.IO.File.OpenRead(p.File);
            return new Part(p.Rid, f.Length, Convert.ToHexStringLower(SHA256.HashData(f)));
        }).ToList();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Manifest(version.ToString(3), list));
        var signature = key.SignData(Signed(manifest), HashAlgorithmName.SHA256);

        var temp = target + ".part";
        using (var output = System.IO.File.Create(temp))
        {
            var number = new byte[4];
            output.Write(Magic);
            BinaryPrimitives.WriteInt32LittleEndian(number, manifest.Length);
            output.Write(number);
            output.Write(manifest);
            BinaryPrimitives.WriteInt32LittleEndian(number, signature.Length);
            output.Write(number);
            output.Write(signature);
            foreach (var p in parts)
            {
                using var f = System.IO.File.OpenRead(p.File);
                f.CopyTo(output);
            }
        }
        MoveOver(temp, target);
    }

    /// <summary>Zamjenjuje paket i dok ga drugo računalo preuzima; File.Move to na Windowsu ne dopušta.</summary>
    internal static void MoveOver(string from, string to)
    {
        if (System.IO.File.Exists(to)) System.IO.File.Replace(from, to, null);
        else System.IO.File.Move(from, to);
    }

    /// <summary>Čitanje ne smije spriječiti zamjenu paketa novijim.</summary>
    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.Asynchronous);

    private static byte[] Signed(byte[] manifest) => [.. Magic, .. manifest];
    private static UpdateException Invalid(Exception? inner = null) => new("Paket nadogradnje je oštećen ili nepotpun.", inner);
}
