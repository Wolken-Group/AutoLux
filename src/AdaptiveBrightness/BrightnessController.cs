using System.Management;
using System.Runtime.InteropServices;

namespace AdaptiveBrightness;

/// <summary>
/// Reads and sets the brightness of the built-in display through WMI (root\wmi).
/// Works as LocalSystem in session 0. External monitors (DDC/CI) are not covered.
/// </summary>
internal sealed class BrightnessController
{
    private byte[] _levels = Array.Empty<byte>();
    private DateTime _levelsRead = DateTime.MinValue;

    /// <summary>Returns the current brightness (0..100) or null if the device has no controllable panel.</summary>
    public int? GetCurrent()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness, Active FROM WmiMonitorBrightness");
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    if (mo["Active"] is bool active && !active) continue;
                    return Convert.ToInt32(mo["CurrentBrightness"]);
                }
            }
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.NotSupported || ex.ErrorCode == ManagementStatus.InvalidClass)
        {
            // desktop PC / external monitor only
        }
        catch (Exception ex)
        {
            FileLog.Debug($"WMI GetCurrent: {ex.Message}");
        }
        return null;
    }

    /// <summary>Brightness levels that the panel accepts (often 0..100 in steps of 1, sometimes coarser).</summary>
    public byte[] GetLevels()
    {
        if (_levels.Length > 0 && DateTime.UtcNow - _levelsRead < TimeSpan.FromMinutes(10)) return _levels;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT Level, Active FROM WmiMonitorBrightness");
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    if (mo["Active"] is bool active && !active) continue;
                    if (mo["Level"] is byte[] lv && lv.Length > 0)
                    {
                        _levels = lv.OrderBy(x => x).ToArray();
                        _levelsRead = DateTime.UtcNow;
                        return _levels;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Debug($"WMI GetLevels: {ex.Message}");
        }
        return _levels;
    }

    /// <summary>Snaps a percentage to the nearest level the panel supports.</summary>
    public int Snap(int percent)
    {
        var lv = GetLevels();
        if (lv.Length == 0) return Math.Clamp(percent, 0, 100);
        int best = lv[0];
        foreach (var l in lv)
            if (Math.Abs(l - percent) < Math.Abs(best - percent)) best = l;
        return best;
    }

    /// <summary>Sets the brightness (0..100). Returns false if it failed.</summary>
    public bool Set(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            bool done = false;
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    if (mo["Active"] is bool active && !active) continue;
                    mo.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)percent });
                    done = true;
                }
            }
            return done;
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Helligkeit setzen fehlgeschlagen: {ex.Message}");
            return false;
        }
    }
}

/// <summary>Battery / AC state via GetSystemPowerStatus.</summary>
internal static class PowerState
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    /// <summary>True when running on battery (AC line status 0).</summary>
    public static bool OnBattery()
    {
        return GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;
    }
}
