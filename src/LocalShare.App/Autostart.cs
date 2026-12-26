using System.Security;
using Microsoft.Win32;

namespace LocalShare.App;

/// <summary>Pokretanje s prijavom u računalo, samo za trenutačnog korisnika.</summary>
internal static class Autostart
{
    public const string BackgroundArgument = "--u-pozadini";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "LocalShare";

    /// <summary>Isključeno za probne profile i testove, da ne diraju postavke sustava.</summary>
    public static bool IsAvailable => Program.DataDir.Length > 0 && Program.Profile.Length == 0 && Command is not null;

    public static bool IsEnabled => IsAvailable && Read() is not null;

    public static void Set(bool on)
    {
        if (!IsAvailable || on == IsEnabled) return;
        try { Write(on); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { Program.Log(e); }
    }

    /// <summary>Ako je program u međuvremenu premješten, zapis mora pokazivati na novo mjesto.</summary>
    public static void Repair()
    {
        if (IsAvailable && Read() is { } current && current != Command)
        {
            try { Write(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { Program.Log(e); }
        }
    }

    private static string AgentFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "io.github.croivan.localshare.plist");

    private static string? Command
    {
        get
        {
            if (Environment.ProcessPath is not { } exe) return null;
            if (OperatingSystem.IsWindows()) return $"\"{exe}\" {BackgroundArgument}";
            if (!OperatingSystem.IsMacOS()) return null;
            var i = exe.IndexOf(".app/", StringComparison.Ordinal);
            if (i < 0) return null;
            // Preko "open", da macOS dopuštenja (lokalna mreža) veže uz aplikaciju, a ne uz launchd.
            string[] args = ["/usr/bin/open", "-g", "-j", "-a", exe[..(i + 4)], "--args", BackgroundArgument];
            return $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                <key>Label</key><string>io.github.croivan.localshare</string>
                <key>ProgramArguments</key><array>{string.Concat(args.Select(a => $"<string>{SecurityElement.Escape(a)}</string>"))}</array>
                <key>RunAtLoad</key><true/>
                </dict></plist>
                """;
        }
    }

    private static string? Read()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) as string;
        }
        try { return File.ReadAllText(AgentFile); }
        catch (IOException) { return null; }
    }

    private static void Write(bool on)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue(Name, Command!);
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
        else if (on)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AgentFile)!);
            File.WriteAllText(AgentFile, Command);
        }
        else File.Delete(AgentFile);
    }
}
