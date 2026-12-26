namespace LocalShare.Core;

/// <summary>Popis onoga što se šalje, složen prije početka prijenosa.</summary>
internal sealed class SendManifest
{
    public List<string> Sources { get; } = [];
    public OfferDto Offer { get; } = new([], []);
    public List<string> Skipped { get; } = [];

    public static SendManifest Build(IEnumerable<string> paths, CancellationToken ct)
    {
        var m = new SendManifest();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            var isFolder = Directory.Exists(path);
            var name = Path.GetFileName(path);
            if (name.Length == 0) name = "Disk " + path.TrimEnd('\\', '/', ':');

            // Dvije mape istog imena s različitih mjesta ne smiju se spojiti u jednu.
            var root = name;
            for (var n = 2; !roots.Add(root); n++) root = Names.Numbered(name, n, isFolder);

            if (isFolder) m.AddFolder(new DirectoryInfo(raw), root, ct);
            else m.AddFile(new FileInfo(path), root);
        }
        return m;
    }

    private void AddFolder(DirectoryInfo folder, string relative, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FileSystemInfo[] items;
        try
        {
            items = folder.GetFileSystemInfos();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Skipped.Add($"{relative}: nema pristupa mapi");
            return;
        }

        if (items.Length == 0) Offer.Folders.Add(relative);
        foreach (var item in items)
        {
            var path = relative + "/" + item.Name;
            // Poveznice se ne slijede: mogle bi izaći iz mape ili se vrtjeti u krug.
            if (item.LinkTarget is not null) Skipped.Add($"{path}: poveznica (link) se ne šalje");
            else if (item is DirectoryInfo sub) AddFolder(sub, path, ct);
            else AddFile((FileInfo)item, path);
        }
    }

    private void AddFile(FileInfo file, string relative)
    {
        try
        {
            Offer.Files.Add(new FileEntry(relative, file.Length, file.LastWriteTimeUtc));
            Sources.Add(file.FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Skipped.Add($"{relative}: datoteka se ne može pročitati");
        }
    }
}
