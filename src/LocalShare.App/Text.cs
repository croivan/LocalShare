namespace LocalShare.App;

/// <summary>Brojevi i količine u hrvatskom obliku.</summary>
internal static class Text
{
    public static string Plural(long n, string one, string few, string many)
    {
        var form = (n % 10, n % 100) switch
        {
            (1, not 11) => one,
            ( >= 2 and <= 4, not (12 or 13 or 14)) => few,
            _ => many,
        };
        return $"{n:N0} {form}";
    }

    public static string When(DateTime t) => (DateTime.Today - t.Date).Days switch
    {
        0 => "danas",
        1 => "jučer",
        _ when t.Year == DateTime.Today.Year => t.ToString("d. M."),
        _ => t.ToString("d. M. yyyy."),
    } + t.ToString(" 'u' HH:mm");

    public static string Capital(string s) => char.ToUpper(s[0]) + s[1..];

    public static string Files(long n) => Plural(n, "datoteka", "datoteke", "datoteka");

    public static string Size(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (bytes >= 1000 && i < units.Length - 1) { bytes /= 1024; i++; }
        return i == 0 || bytes >= 100 ? $"{bytes:N0} {units[i]}" : $"{bytes:N1} {units[i]}";
    }

    public static string Remaining(double seconds) => seconds switch
    {
        < 1 => "još trenutak",
        < 60 => $"još\u00A0{Math.Ceiling(seconds):N0}\u00A0s",
        < 3600 => $"još\u00A0{Math.Ceiling(seconds / 60):N0}\u00A0min",
        < 360_000 => $"još\u00A0{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min",
        _ => "još jako dugo",
    };
}
