using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using LocalShare.Core;

namespace LocalShare.App;

/// <summary>
/// Zamjena programa novom verzijom. Program se ne može pouzdano zamijeniti dok radi, pa to napravi nova verzija pokrenuta sa
/// strane: pričeka da se stara ugasi, zamijeni je i pokrene. Ako se nova ne pokrene, vraća staru.
/// </summary>
internal static class Updater
{
    public const string ReplaceArgument = "--zamijeni";
    public const string UpdatedArgument = "--nadogradeno";
    public const string Repository = "https://github.com/croivan/LocalShare";

    // Sinkronizacija preskače "~$…", pa međustanja ne odlaze na drugo računalo ako je program u sinkroniziranoj mapi.
    private static string Sibling(string target, string what) =>
        Path.Combine(Path.GetDirectoryName(target)!, $"~${Path.GetFileNameWithoutExtension(target)}-{what}{Path.GetExtension(target)}");

    private static string Dir => Path.Combine(Program.DataDir, "nadogradnja");
    private static string Staging => Path.Combine(Dir, "novo");
    private static string SuccessFile => Path.Combine(Dir, "uspjeh");
    private static string ReadyFile => Path.Combine(Dir, "spreman");
    private static string ErrorFile => Path.Combine(Dir, "greska.txt");

    /// <summary>Ono što se zamjenjuje: LocalShare.exe ili LocalShare.app. Null ako je program pokrenut iz razvojne mape.</summary>
    public static string? Target { get; } = FindTarget(Environment.ProcessPath);

    private static string? FindTarget(string? exe)
    {
        if (exe is null) return null;
        if (OperatingSystem.IsWindows())
            return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "LocalShare.dll"))
                && Path.GetFileName(exe).StartsWith("LocalShare", StringComparison.OrdinalIgnoreCase) ? exe : null;
        var i = exe.IndexOf(".app/", StringComparison.Ordinal);
        return i < 0 ? null : exe[..(i + 4)];
    }

    /// <summary>Priprema novu verziju sa strane. Ništa postojeće još nije dirano. Vraća program koji treba pokrenuti.</summary>
    public static async Task<string> PrepareAsync(UpdatePackage package, string target)
    {
        if (target.Contains("/AppTranslocation/", StringComparison.Ordinal))
            throw new UpdateException("Povuci LocalShare u mapu Aplikacije, otvori ga odande pa pokušaj ponovno.");
        try
        {
            var probe = Sibling(target, "proba") + ".txt";
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Nemam dozvolu za pisanje u mapu {Path.GetDirectoryName(target)}. Premjesti LocalShare u svoju mapu pa pokušaj ponovno.", e);
        }

        try
        {
            Delete(Staging);
            Directory.CreateDirectory(Staging);
            if (OperatingSystem.IsWindows())
            {
                var exe = Path.Combine(Staging, "LocalShare.exe");
                await package.ExtractAsync(UpdatePackage.CurrentRid, exe);
                return exe;
            }

            var archive = Path.Combine(Staging, "LocalShare.tar.gz");
            await package.ExtractAsync(UpdatePackage.CurrentRid, archive);
            await using (var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gzip, Staging, overwriteFiles: false);
            File.Delete(archive);
            var app = Path.Combine(Staging, "LocalShare.app");
            return Path.Combine(app, "Contents", "MacOS", "LocalShare");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            throw new UpdateException("Nadogradnja se ne može pripremiti: " + e.Message, e);
        }
    }

    /// <summary>Pokreće zamjenu i čeka da se pomoćni program javi. Tek se nakon toga smijemo ugasiti.</summary>
    public static async Task LaunchAsync(string prepared, string target)
    {
        try
        {
            File.Delete(ReadyFile);
            using var helper = Process.Start(new ProcessStartInfo(prepared, [ReplaceArgument, Environment.ProcessId.ToString(), target, Program.Profile])
            {
                UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            })!;
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(30) && !helper.HasExited; await Task.Delay(100))
                if (File.Exists(ReadyFile)) return;
            if (!helper.HasExited) helper.Kill();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new UpdateException("Nova verzija se ne može pokrenuti: " + e.Message, e);
        }
        throw new UpdateException("Nova verzija se ne može pokrenuti, pa je ostala stara. Možda ju je zaustavio antivirusni program.");
    }

    // ---------- Radi u novoj verziji, pokrenutoj sa strane ----------

    public static int Replace(int oldProcess, string target)
    {
        string fresh = Sibling(target, "novo"), old = Sibling(target, "staro"), failed = Sibling(target, "neuspjelo");
        try
        {
            if (OperatingSystem.IsMacOS()) _ = setsid(); // da nas gašenje starog programa ne povuče za sobom
            File.WriteAllBytes(ReadyFile, []);
            WaitForExit(oldProcess);
            File.Delete(SuccessFile);
            // Sporo kopiranje ide prije zamjene, pa su kritična samo dva brza preimenovanja.
            Retry(() => Delete(fresh));
            CopyTo(fresh);
            Retry(() => Delete(old));
            Retry(() => Move(target, old));
        }
        catch (Exception e)
        {
            Program.Log(e);
            Ignore(() => Delete(fresh));
            Report("Nadogradnja nije uspjela, pa i dalje radi stara verzija. " + Explain(e));
            Ignore(() => Start(target, updated: false).Dispose());
            return 1;
        }

        string reason;
        try
        {
            Retry(() => Move(fresh, target));
            using var app = Start(target, updated: true);
            if (Survives(app))
            {
                if (File.Exists(SuccessFile)) Ignore(() => Retry(() => Delete(old)));
                if (OperatingSystem.IsMacOS()) Ignore(app.Kill); // to je samo naredba "open" koja čeka, ne LocalShare
                return 0;
            }
            reason = "Nova verzija se nije uspjela pokrenuti, pa je vraćena stara.";
        }
        catch (Exception e)
        {
            Program.Log(e);
            reason = "Nadogradnja nije uspjela, pa je vraćena stara verzija. " + Explain(e);
        }

        try
        {
            // Prvo vrati staru verziju, a brisanje neuspjele može i ne uspjeti.
            Retry(() => Delete(failed));
            if (Exists(target)) Retry(() => Move(target, failed));
            Retry(() => Move(old, target));
            Ignore(() => Delete(failed));
            Report(reason);
            Start(target, updated: false).Dispose();
        }
        catch (Exception e) { Program.Log(e); }
        return 1;
    }

    private static void CopyTo(string fresh)
    {
        var exe = Environment.ProcessPath!;
        if (OperatingSystem.IsWindows()) { File.Copy(exe, fresh); return; }
        // ditto čuva dozvole i dijelove potpisa koji stoje izvan samih datoteka.
        RunAsync("/usr/bin/ditto", FindTarget(exe)!, fresh).GetAwaiter().GetResult();
    }

    private static Process Start(string target, bool updated)
    {
        List<string> args = [];
        if (Program.Profile.Length > 0) args.AddRange(["--profil", Program.Profile]);
        if (updated) args.Add(UpdatedArgument);
        return OperatingSystem.IsMacOS()
            ? Process.Start("/usr/bin/open", ["-n", "-W", target, "--args", .. args])
            : Process.Start(new ProcessStartInfo(target, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! })!;
    }

    /// <summary>Nova verzija javi kad je pokrenula mrežu. Ako radi a ne javlja se, vjerojatno je samo spora, pa je ne diramo.</summary>
    private static bool Survives(Process app)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromMinutes(1); Thread.Sleep(200))
        {
            if (File.Exists(SuccessFile)) return true;
            if (!app.HasExited) continue;
            Thread.Sleep(500);
            return File.Exists(SuccessFile);
        }
        return true;
    }

    private static void WaitForExit(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            if (process.WaitForExit(TimeSpan.FromSeconds(30))) return;
            process.Kill(); // sve je već spremio, a zapeo je pri gašenju
            process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { } // već je ugašen
    }

    private static string Explain(Exception e) => OperatingSystem.IsMacOS() && e is (UnauthorizedAccessException or IOException)
        ? "Ako te macOS pita smije li LocalShare mijenjati aplikacije, dopusti (Privatnost i sigurnost → Upravljanje aplikacijama) pa pokušaj ponovno. " + e.Message
        : e.Message;

    private static void Report(string text) => Ignore(() => File.WriteAllText(ErrorFile, text));

    // ---------- Radi u programu nakon pokretanja ----------

    /// <summary>Poziva se kad je program stvarno proradio. Vraća poruku za korisnika ili null.</summary>
    public static string? OnStarted(Version version)
    {
        if (!Directory.Exists(Dir)) return null;
        string? message = null;
        try
        {
            if (File.Exists(ErrorFile))
            {
                message = File.ReadAllText(ErrorFile);
                File.Delete(ErrorFile);
            }
            if (Program.JustUpdated)
            {
                File.WriteAllBytes(SuccessFile, []);
                message = $"LocalShare je ažuriran na verziju {version.ToString(3)}.";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Program.Log(e); }
        // Bez poruke zamjena možda upravo traje (netko je program otvorio usred nje), pa ne diramo njezine datoteke.
        if (message is not null) _ = Task.Run(CleanUpAsync);
        return message;
    }

    /// <summary>Pomoćni program se gasi tek nakon što mu se javimo, pa brisanje pokušavamo neko vrijeme.</summary>
    private static async Task CleanUpAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(3000);
            try
            {
                Delete(Staging);
                if (Target is not null)
                    foreach (var rest in (string[])["staro", "novo", "neuspjelo"]) Delete(Sibling(Target, rest));
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------- Pomoćno ----------

    private static void Move(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Antivirus ili sinkronizacija mogu nakratko držati datoteku.</summary>
    private static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception e) when (i < 20 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(500); }
        }
    }

    private static void Ignore(Action action)
    {
        try { action(); }
        catch (Exception e) { Program.Log(e); }
    }

    private static async Task RunAsync(string program, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardError = true })!;
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new IOException($"{Path.GetFileName(program)}: {error.Trim()}");
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int setsid();
}
