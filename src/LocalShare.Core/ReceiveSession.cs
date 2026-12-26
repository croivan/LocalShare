using System.Security.Cryptography;

namespace LocalShare.Core;

/// <summary>
/// Primanje jednog prijenosa. Svaka datoteka se prvo piše u skrivenu privremenu mapu, a na svoje mjesto
/// dolazi tek kad se kontrolni zbroj složi. Postojeće datoteke se nikad ne prepisuju.
/// </summary>
internal sealed class ReceiveSession
{
    public const string StagingPrefix = ".slanje-";

    private readonly OfferDto _offer;
    private readonly string[][] _paths;
    private readonly string _root;
    private readonly string _staging;
    private readonly bool[] _received;
    private readonly Dictionary<string, string> _rootNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly bool _singleRoot;

    public string Id { get; }
    public Transfer Transfer { get; }

    private ReceiveSession(string id, Transfer transfer, OfferDto offer, string[][] paths, string root)
    {
        Id = id;
        Transfer = transfer;
        _offer = offer;
        _paths = paths;
        _root = root;
        _staging = Path.Combine(root, StagingPrefix + id);
        _received = new bool[offer.Files.Count];
        _singleRoot = paths.Select(p => p[0]).Concat(offer.Folders.Select(f => Names.SafeSegments(f)![0]))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
    }

    /// <summary>Provjerava ponudu s mreže prije nego što je itko vidi.</summary>
    public static bool IsValid(OfferDto? offer)
    {
        if (offer?.Files is null || offer.Folders is null) return false;
        if (offer.Files.Count + offer.Folders.Count is 0 or > 200_000) return false;
        long total = 0;
        foreach (var f in offer.Files)
        {
            if (f is null || f.Size < 0 || f.Size > long.MaxValue / 4 - total) return false;
            total += f.Size;
            if (Names.SafeSegments(f.Path) is null) return false;
        }
        return offer.Folders.All(f => Names.SafeSegments(f) is not null);
    }

    public static ReceiveSession Create(string id, Transfer transfer, OfferDto offer, string root)
    {
        var paths = offer.Files.Select(f => Names.SafeSegments(f.Path)!).ToArray();
        var session = new ReceiveSession(id, transfer, offer, paths, Path.GetFullPath(root));
        Directory.CreateDirectory(session._staging);
        if (OperatingSystem.IsWindows()) File.SetAttributes(session._staging, FileAttributes.Directory | FileAttributes.Hidden);
        transfer.SavedPath = session._root;
        try
        {
            foreach (var folder in offer.Folders)
                Directory.CreateDirectory(session.FolderFor([.. Names.SafeSegments(folder)!, ""]));
        }
        catch
        {
            session.Cleanup();
            throw;
        }
        return session;
    }

    /// <summary>Prima jednu datoteku. Vraća kod greške ili null ako je sve u redu.</summary>
    public async Task<string?> ReceiveAsync(int index, long? length, Stream body, CancellationToken aborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, Transfer.Token);
        var ct = linked.Token;
        await _gate.WaitAsync(ct);
        try
        {
            if (index < 0 || index >= _received.Length || _received[index]) return ErrorCodes.BadRequest;
            var entry = _offer.Files[index];
            if (length != entry.Size + SHA256.HashSizeInBytes) return ErrorCodes.BadRequest;

            var part = Path.Combine(_staging, index + ".dio");
            try
            {
                if (await IncomingFile.WriteAsync(part, entry.Size, body, Transfer.AddBytes, ct) is null)
                {
                    Transfer.AddProblem($"{entry.Path}: kontrolni zbroj se ne slaže, datoteka je odbačena");
                    return ErrorCodes.BadChecksum;
                }
                IncomingFile.SetModified(part, entry.ModifiedUtc);
                IncomingFile.RestoreExecutable(part, entry.Path);
                var final = MoveIntoPlace(part, _paths[index]);
                if (_singleRoot && _paths[index].Length == 1) Transfer.SavedPath = final;
                _received[index] = true;
                Transfer.FileDone();
                return null;
            }
            finally
            {
                IncomingFile.TryDelete(part);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private string MoveIntoPlace(string part, string[] segments)
    {
        var folder = FolderFor(segments);
        Directory.CreateDirectory(folder);
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, Names.Numbered(segments[^1], n));
            if (Path.Exists(target)) continue;
            try
            {
                File.Move(part, target, overwrite: false);
                return target;
            }
            catch (IOException) when (Path.Exists(target))
            {
                // Netko je u međuvremenu napravio datoteku istog imena; probaj sljedeći broj.
            }
        }
    }

    /// <summary>Mapa u koju ide datoteka. Prva razina dobiva novo ime ako već postoji.</summary>
    private string FolderFor(string[] segments)
    {
        if (segments.Length == 1) return _root;
        if (!_rootNames.TryGetValue(segments[0], out var name))
        {
            for (var n = 1; ; n++)
            {
                name = Names.Numbered(segments[0], n, isFolder: true);
                if (!Path.Exists(Path.Combine(_root, name))) break;
            }
            Directory.CreateDirectory(Path.Combine(_root, name));
            _rootNames[segments[0]] = name;
            if (_singleRoot) Transfer.SavedPath = Path.Combine(_root, name);
        }
        var folder = Path.GetFullPath(Path.Combine([_root, name, .. segments[1..^1]]));
        // Druga brava: imena su već očišćena, ali ništa ne smije završiti izvan mape za primanje.
        if (!folder.StartsWith(Path.TrimEndingDirectorySeparator(_root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Putanja izlazi iz mape za primanje.");
        return folder;
    }

    public void Finish()
    {
        var missing = _received.Count(r => !r);
        if (missing > 0 && Transfer.Problems.Count == 0)
            Transfer.AddProblem($"Nije stiglo datoteka: {missing}");
        if (missing > 0 && missing == _received.Length)
            Transfer.Finish(TransferState.Failed, "Nijedna datoteka nije stigla.");
        else
            Transfer.Finish(TransferState.Completed);
        Cleanup();
    }

    public void Cleanup()
    {
        try { Directory.Delete(_staging, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Briše ostatke prijenosa koje je prekinulo gašenje aplikacije ili računala.</summary>
    public static void RemoveLeftovers(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root, StagingPrefix + "*"))
            {
                var id = Path.GetFileName(dir)[StagingPrefix.Length..];
                if (id.Length == 32 && id.All(char.IsAsciiHexDigitLower) &&
                    Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1))
                    Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
