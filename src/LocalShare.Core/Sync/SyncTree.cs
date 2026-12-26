using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace LocalShare.Core;

/// <summary>
/// Sinkronizirana mapa na disku. Ništa se ne briše niti prepisuje bez kopije u košu
/// (<c>.slanje-kos</c> unutar mape), koji se prazni nakon 30 dana.
/// </summary>
internal sealed class SyncTree(string root, string id)
{
    private const string Marker = ".slanje-mapa";
    private const string Staging = ".slanje-dio";
    public const string Trash = ".slanje-kos";
    private const int TrashDays = 30;

    public sealed record Item(string FullPath, bool IsFolder, long Size, long Ticks);

    public sealed class Listing
    {
        public Dictionary<string, Item> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Putanje koje nismo mogli pročitati. Njihov sadržaj se ne smije smatrati obrisanim.</summary>
        public List<string> Unknown { get; } = [];
        public List<string> Problems { get; } = [];

        public bool IsUnknown(string key) => Unknown.Any(u =>
            u.Length == 0 || key.Equals(u, StringComparison.OrdinalIgnoreCase) || key.StartsWith(u + "/", StringComparison.OrdinalIgnoreCase));
    }

    public string Root { get; } = Path.GetFullPath(root);

    // ---------- Je li to doista ta mapa ----------

    public void Initialize()
    {
        Directory.CreateDirectory(Root);
        var marker = Path.Combine(Root, Marker);
        if (File.Exists(marker)) File.SetAttributes(marker, FileAttributes.Normal);
        File.WriteAllText(marker, id);
        Hide(marker);
    }

    /// <summary>
    /// Oznaka u mapi čuva od katastrofe: kad se vanjski disk isključi ili se mapa premjesti,
    /// prazna mapa bi inače izgledala kao da je sve obrisano.
    /// </summary>
    public bool IsAvailable()
    {
        try { return File.ReadAllText(Path.Combine(Root, Marker)).Trim() == id; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---------- Imena ----------

    public static bool IsIgnored(string name) =>
        name.StartsWith(".slanje-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~$", StringComparison.Ordinal) || IsSystemJunk(name) ||
        name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemJunk(string name) =>
        name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pri sinkronizaciji se imena ne popravljaju, nego odbijaju: popravljeno ime bi se vratilo kao nova datoteka.
    /// </summary>
    public static bool IsValidKey(string? key) =>
        Names.SafeSegments(key) is { } parts && string.Join('/', parts) == key && !parts.Any(IsIgnored);

    public string PathOf(string key)
    {
        var full = Path.GetFullPath(Path.Combine([Root, .. key.Split('/')]));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Putanja izlazi iz mape.");
        return full;
    }

    /// <summary>Poveznica unutar mape mogla bi zapisivanje odvesti izvan nje.</summary>
    public bool PassesThroughLink(string key)
    {
        var path = Root;
        foreach (var part in key.Split('/'))
        {
            path = Path.Combine(path, part);
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is not null) return true;
            if (!info.Exists) return false;
        }
        return false;
    }

    // ---------- Čitanje ----------

    public Listing List(CancellationToken ct)
    {
        var listing = new Listing();
        List(new DirectoryInfo(Root), "", listing, ct);
        return listing;
    }

    private static void List(DirectoryInfo folder, string prefix, Listing listing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FileSystemInfo[] items;
        try
        {
            items = folder.GetFileSystemInfos();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            listing.Unknown.Add(prefix.TrimEnd('/'));
            listing.Problems.Add($"{(prefix.Length == 0 ? folder.Name : prefix.TrimEnd('/'))}: nema pristupa mapi");
            return;
        }
        foreach (var info in items)
        {
            if (IsIgnored(info.Name)) continue;
            string key;
            try { key = prefix + info.Name.Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { continue; }
            try
            {
                if (info.LinkTarget is not null)
                {
                    listing.Unknown.Add(key);
                    continue;
                }
                if (!IsValidKey(key) || listing.Items.ContainsKey(key))
                {
                    listing.Unknown.Add(key);
                    listing.Problems.Add($"{key}: takvo ime ne radi na oba računala, preimenuj ga");
                    continue;
                }
                var item = info is FileInfo file
                    ? new Item(file.FullName, false, file.Length, file.LastWriteTimeUtc.Ticks)
                    : new Item(info.FullName, true, 0, 0);
                listing.Items[key] = item;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                listing.Unknown.Add(key);
                continue;
            }
            if (info is DirectoryInfo sub) List(sub, key + "/", listing, ct);
        }
    }

    /// <summary>Hash sadržaja. Baca IOException ako datoteku netko upravo piše.</summary>
    public static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 0,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            for (int n; (n = await file.ReadAsync(buffer, ct)) > 0;) hash.AppendData(buffer, 0, n);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Hash trenutačne datoteke, ili null ako je nema. Nepromijenjenu datoteku ne čita ponovno.</summary>
    public async Task<string?> CurrentHashAsync(string key, SyncIndex index, CancellationToken ct)
    {
        var file = new FileInfo(PathOf(key));
        if (!file.Exists) return null;
        if (index.Find(key) is { IsFolder: false, Gone: false } known && known.Size == file.Length && known.Ticks == file.LastWriteTimeUtc.Ticks) return known.Hash;
        return await HashAsync(file.FullName, ct);
    }

    // ---------- Pisanje ----------

    public string NewStagingFile()
    {
        var folder = Path.Combine(Root, Staging);
        if (!Directory.Exists(folder)) { Directory.CreateDirectory(folder); Hide(folder); }
        return Path.Combine(folder, Guid.NewGuid().ToString("N"));
    }

    public void ClearStaging()
    {
        try { if (Directory.Exists(Path.Combine(Root, Staging))) Directory.Delete(Path.Combine(Root, Staging), recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Stavlja novu verziju na mjesto. Stara ide u koš ili, ako je i ona mijenjana, ostaje pokraj kao kopija sukoba.</summary>
    /// <returns>Ime kopije sukoba ili null.</returns>
    public string? Replace(string key, string part, string? conflictLabel)
    {
        var target = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string? moved = null;
        if (File.Exists(target)) moved = conflictLabel is null ? MoveToTrash(key) : MoveAside(target, conflictLabel);
        try
        {
            File.Move(part, target, overwrite: false);
        }
        catch when (moved is not null && !File.Exists(target))
        {
            File.Move(moved, target);
            throw;
        }
        return conflictLabel is null || moved is null ? null : Path.GetFileName(moved);
    }

    private static string MoveAside(string target, string label)
    {
        var name = Path.GetFileName(target);
        var ext = Path.GetExtension(name);
        if (ext.Length == name.Length) ext = "";
        var stem = name[..^ext.Length];
        if (stem.Length > 120) stem = stem[..120];
        return MoveUnique(target, Path.GetDirectoryName(target)!, $"{stem} ({label}){ext}");
    }

    public string MoveToTrash(string key)
    {
        var trash = Path.Combine(Root, Trash);
        if (!Directory.Exists(trash)) { Directory.CreateDirectory(trash); Hide(trash); }
        var parts = key.Split('/');
        var folder = Path.Combine([trash, DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), .. parts[..^1]]);
        Directory.CreateDirectory(folder);
        return MoveUnique(PathOf(key), folder, parts[^1]);
    }

    private static string MoveUnique(string source, string folder, string name)
    {
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, Names.Numbered(name, n));
            if (Path.Exists(target)) continue;
            File.Move(source, target, overwrite: false);
            return target;
        }
    }

    /// <summary>Briše mapu samo ako u njoj nema ničega osim sistemskih sitnica.</summary>
    public bool RemoveFolderIfEmpty(string key)
    {
        var path = PathOf(key);
        if (!Directory.Exists(path)) return true;
        var rest = Directory.GetFileSystemEntries(path);
        if (rest.Any(r => !IsSystemJunk(Path.GetFileName(r)))) return false;
        foreach (var junk in rest) { File.SetAttributes(junk, FileAttributes.Normal); File.Delete(junk); }
        Directory.Delete(path);
        return true;
    }

    public void EmptyOldTrash()
    {
        try
        {
            var trash = Path.Combine(Root, Trash);
            if (!Directory.Exists(trash)) return;
            foreach (var day in Directory.EnumerateDirectories(trash))
                if (DateTime.TryParseExact(Path.GetFileName(day), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var date) && date < DateTime.Now.Date.AddDays(-TrashDays))
                    Directory.Delete(day, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void Hide(string path)
    {
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
    }
}
