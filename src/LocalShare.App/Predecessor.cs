using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LocalShare.App;

/// <summary>Do verzije 0.3 program se zvao Slanje. Pri prvom pokretanju preuzima njegov identitet, uparivanja i postavke.</summary>
internal static class Predecessor
{
    private const string OldName = "Slanje";
    private static string OldAgentFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "local.slanje.datoteke.plist");

    /// <summary>Vraća false ako korisnik ne želi zatvoriti stari program, pa ni mi ne smijemo raditi.</summary>
    public static bool TakeOver(string dataDir, string oldDataDir)
    {
        // Datoteka identiteta postoji čim je program jednom proradio; mapa sama može biti i prazna.
        if (File.Exists(Path.Combine(dataDir, "identitet.bin")) || !File.Exists(Path.Combine(oldDataDir, "identitet.bin"))) return true;
        while (true)
        {
            var running = IsRunning(oldDataDir);
            if (running && !Ask("Slanje se sada zove LocalShare. Stari program još radi i treba ga zatvoriti; uparena računala i postavke ostaju. Zatvoriti ga?")) return false;
            try
            {
                if (running) CloseOld();
                Directory.CreateDirectory(Path.GetDirectoryName(dataDir)!);
                if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
                Directory.Move(oldDataDir, dataDir);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Bez starih podataka bismo bili novo, neupareno računalo. Radije pitamo ponovno.
                Directory.CreateDirectory(dataDir);
                Program.Log(e);
                if (!Ask("LocalShare ne može preuzeti postavke starog programa Slanje. Zatvori ga ručno. Pokušati ponovno?")) return false;
            }
        }
    }

    private static void CloseOld()
    {
        foreach (var p in Process.GetProcessesByName(OldName))
            using (p)
            {
                p.Kill(); // postavke su uvijek već na disku
                p.WaitForExit(5000);
            }
    }

    private static bool IsRunning(string dataDir)
    {
        var file = Path.Combine(dataDir, "radi.lock");
        if (!File.Exists(file)) return false;
        try { using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
    }

    /// <summary>Ako se stari program pokretao s računalom, sada se umjesto njega pokreće ovaj.</summary>
    public static void TakeOverAutostart()
    {
        if (!Autostart.IsAvailable) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                if (key?.GetValue(OldName) is null) return;
                Autostart.Set(true);
                key.DeleteValue(OldName, throwOnMissingValue: false);
            }
            else if (File.Exists(OldAgentFile))
            {
                Autostart.Set(true);
                File.Delete(OldAgentFile);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Program.Log(e); }
    }

    private static bool Ask(string text)
    {
        if (OperatingSystem.IsWindows()) return MessageBox(0, text, "LocalShare", 0x1 | 0x40 | 0x10000) == 1; // U redu/Odustani, ispred ostalih prozora
        using var p = Process.Start("/usr/bin/osascript", ["-e", $"display dialog \"{text}\" with title \"LocalShare\" buttons {{\"Odustani\", \"U redu\"}} default button 2 cancel button 1"]);
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);
}
