using System.Text;

namespace LocalShare.Core;

/// <summary>Čišćenje imena koja stižu s mreže: imena uređaja, datoteka i mapa.</summary>
public static class Names
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Ime uređaja za prikaz: bez kontrolnih znakova, najviše 40 znakova.</summary>
    public static string Clean(string? name, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var rune in (name ?? "").EnumerateRunes())
        {
            if (Rune.IsControl(rune) || IsDirectional(rune.Value)) continue;
            if (sb.Length + rune.Utf16SequenceLength > 40) break;
            sb.Append(rune.ToString());
        }
        var clean = sb.ToString().Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    /// <summary>
    /// Pretvara putanju s mreže ("mapa/slika.jpg") u sigurne dijelove. Vraća null ako putanja
    /// pokušava izaći iz mape ili je besmislena.
    /// </summary>
    public static string[]? SafeSegments(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4000) return null;
        var parts = path.Split('/');
        if (parts.Length > 64) return null;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] is "" or "." or "..") return null;
            parts[i] = SafeSegment(parts[i]);
        }
        return parts;
    }

    private static string SafeSegment(string segment)
    {
        // Mac često zapisuje "č" kao "c" + kvačica. Windows bi to smatrao drugim imenom, pa ga svodimo na jedan znak.
        try { segment = segment.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return "_"; } // neispravan Unicode

        var sb = new StringBuilder(segment.Length);
        foreach (var c in segment)
            sb.Append(c < 32 || c == 127 || "<>:\"/\\|?*".Contains(c) || IsDirectional(c) ? '_' : c);

        // Windows tiho odbacuje točke i razmake na kraju imena.
        var name = sb.ToString().TrimEnd('.', ' ');
        if (name.Length == 0) name = "_";

        var stem = name.Split('.')[0].TrimEnd(' ');
        if (Reserved.Contains(stem)) name = "_" + name;

        if (name.Length > 200)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            name = name[..(200 - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        return name;
    }

    // Znakovi za smjer pisanja mogu prikriti pravi nastavak ("slika" + RLO + "gpj.exe" izgleda kao "slikaexe.jpg").
    private static bool IsDirectional(int c) =>
        c is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or 0x200E or 0x200F or 0x061C;

    /// <summary>"slika.jpg" → "slika (2).jpg"</summary>
    public static string Numbered(string name, int n, bool isFolder = false)
    {
        if (n < 2) return name;
        var ext = isFolder ? "" : Path.GetExtension(name);
        var stem = ext.Length == 0 || ext.Length == name.Length ? name : name[..^ext.Length];
        if (ext.Length == name.Length) ext = "";
        return $"{stem} ({n}){ext}";
    }
}
