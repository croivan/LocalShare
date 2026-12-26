using System.Runtime.InteropServices;

namespace LocalShare.App;

internal static class SleepGuard
{
    private static System.Diagnostics.Process? _caffeinate;

    /// <summary>Odgađa spavanje računala dok traje prijenos. Poziva se povremeno, pa nema što ostati uključeno.</summary>
    public static void KeepAwake()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetThreadExecutionState(1); // ES_SYSTEM_REQUIRED
        }
        else if (OperatingSystem.IsMacOS() && (_caffeinate is null || _caffeinate.HasExited))
        {
            _caffeinate?.Dispose();
            // Sam se gasi nakon 15 s.
            try { _caffeinate = System.Diagnostics.Process.Start("/usr/bin/caffeinate", ["-i", "-t", "15"]); }
            catch (System.ComponentModel.Win32Exception) { _caffeinate = null; }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
