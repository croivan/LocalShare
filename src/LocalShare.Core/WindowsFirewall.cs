using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace LocalShare.Core;

public enum FirewallState { Ok, NoRule, Blocked }

/// <summary>Provjera i dopuštenje u vatrozidu sustava Windows.</summary>
public static class WindowsFirewall
{
    public const string AllowArgument = "--dopusti-vatrozid";
    private const string RuleName = "LocalShare";
    private const string PolicyKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";

    /// <summary>Čita pravila iz registra, za što ne trebaju administratorska prava.</summary>
    public static FirewallState Check(string exe)
    {
        if (!OperatingSystem.IsWindows()) return FirewallState.Ok;
        try
        {
            return CheckRegistry(exe);
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return FirewallState.Ok; // ne znamo, pa ne plašimo korisnika
        }
    }

    [SupportedOSPlatform("windows")]
    private static FirewallState CheckRegistry(string exe)
    {
        var network = CurrentProfiles().Where(IsEnabled).ToList();
        if (network.Count == 0) return FirewallState.Ok;
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKey + @"\FirewallRules");
        if (key is null) return FirewallState.Ok;
        var rules = new List<string>();
        foreach (var name in key.GetValueNames()) rules.Add(key.GetValue(name) as string ?? "");
        return Evaluate(rules, exe, network);
    }

    public static FirewallState Evaluate(IEnumerable<string> rules, string exe, IReadOnlyCollection<string> networkProfiles)
    {
        var allowed = new HashSet<(string Profile, string Protocol)>();
        foreach (var rule in rules)
        {
            var fields = rule.Split('|').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToLookup(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
            if (fields["Dir"].FirstOrDefault() != "In" || fields["Active"].FirstOrDefault() != "TRUE") continue;
            var app = fields["App"].FirstOrDefault();
            if (app is null || !string.Equals(Environment.ExpandEnvironmentVariables(app), exe, StringComparison.OrdinalIgnoreCase)) continue;

            var profiles = fields["Profile"].ToList();
            var covered = profiles.Count == 0 ? networkProfiles : networkProfiles.Intersect(profiles).ToList();
            if (covered.Count == 0) continue;
            // Zabrana u Windowsu uvijek nadjačava dopuštenje.
            if (fields["Action"].FirstOrDefault() == "Block") return FirewallState.Blocked;
            string[] protocols = fields["Protocol"].FirstOrDefault() switch { null => ["6", "17"], var p => [p] };
            foreach (var profile in covered)
                foreach (var protocol in protocols)
                    allowed.Add((profile, protocol));
        }
        return networkProfiles.All(p => allowed.Contains((p, "6")) && allowed.Contains((p, "17"))) ? FirewallState.Ok : FirewallState.NoRule;
    }

    /// <summary>Ponovno pokreće ovu aplikaciju s administratorskim pravima (Windows pita korisnika) samo da upiše pravilo.</summary>
    public static async Task<bool> RequestAllowAsync(string exe)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe, AllowArgument) { UseShellExecute = true, Verb = "runas" });
            if (process is null) return false;
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // korisnik je odbio
        }
    }

    /// <summary>Izvršava se u povišenom procesu. Dopušta samo ovaj program i samo računala iz lokalne mreže.</summary>
    [SupportedOSPlatform("windows")]
    public static int ApplyRule(string exe)
    {
        Netsh("delete", "rule", "name=all", "dir=in", "program=" + exe); // uklanja i raniju zabranu
        Netsh("delete", "rule", "name=Slanje datoteka", "dir=in"); // pravilo iz vremena prije preimenovanja
        return Netsh("add", "rule", "name=" + RuleName, "dir=in", "action=allow", "program=" + exe,
            "profile=any", "remoteip=localsubnet", "enable=yes");
    }

    private static int Netsh(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in (string[])["advfirewall", "firewall", .. args]) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        return process.ExitCode;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsEnabled(string profile)
    {
        var name = profile == "Private" ? "StandardProfile" : profile + "Profile";
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKey + "\\" + name);
        return key?.GetValue("EnableFirewall") is not 0;
    }

    /// <summary>Vrsta trenutačno spojenih mreža: Public, Private ili Domain.</summary>
    [SupportedOSPlatform("windows")]
    private static List<string> CurrentProfiles()
    {
        var result = new HashSet<string>();
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type is not null)
            {
                dynamic manager = Activator.CreateInstance(type)!;
                foreach (dynamic network in manager.GetNetworks(1))
                    result.Add((int)network.GetCategory() switch { 1 => "Private", 2 => "Domain", _ => "Public" });
            }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
        return result.Count > 0 ? [.. result] : ["Public"];
    }
}
