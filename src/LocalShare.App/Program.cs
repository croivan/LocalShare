using System.Globalization;
using Avalonia;
using LocalShare.Core;

namespace LocalShare.App;

internal static class Program
{
    /// <summary>Zaseban identitet i postavke, npr. za isprobavanje dvije kopije na jednom računalu: LocalShare.exe --profil proba</summary>
    public static string Profile { get; private set; } = "";
    public static string DataDir { get; private set; } = "";
    public static bool StartHidden { get; private set; }
    /// <summary>Upravo nas je pokrenula zamjena verzije.</summary>
    public static bool JustUpdated { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [WindowsFirewall.AllowArgument])
            return OperatingSystem.IsWindows() ? WindowsFirewall.ApplyRule(Environment.ProcessPath!) : 1;

        if (args is [Updater.ReplaceArgument, var process, var target, var profile])
        {
            UseProfile(profile);
            return Updater.Replace(int.Parse(process, CultureInfo.InvariantCulture), target);
        }

        var i = Array.IndexOf(args, "--profil");
        UseProfile(i >= 0 && i + 1 < args.Length ? args[i + 1] : "");
        JustUpdated = args.Contains(Updater.UpdatedArgument);
        StartHidden = args.Contains(Autostart.BackgroundArgument);

        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("hr-HR");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject);

        if (!Predecessor.TakeOver(DataDir, DataDirOf("Slanje"))) return 0;
        using var single = SingleInstance.TryAcquire("LocalShare-" + Profile, showOther: !StartHidden);
        if (single is null) return 0; // već radi; ta kopija je dobila poruku da se pokaže
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    private static void UseProfile(string name)
    {
        Profile = new string([.. name.Where(char.IsLetterOrDigit).Take(30)]);
        DataDir = DataDirOf("LocalShare");
        Directory.CreateDirectory(DataDir);
    }

    private static string DataDirOf(string app) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), app, Profile.Length > 0 ? "profil-" + Profile : "glavni");

    public static void Log(object error)
    {
        try { File.AppendAllText(Path.Combine(DataDir, "greske.log"), $"{DateTime.Now:s} {error}{Environment.NewLine}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
