using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdaptiveBrightness;

/// <summary>Paths shared by service and helper.</summary>
internal static class AppPaths
{
    public const string ServiceName = "AdaptiveBrightness";
    public const string PipeName = "AdaptiveBrightness.Sensors";

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AdaptiveBrightness");

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
}

internal sealed class CurvePoint
{
    /// <summary>Ambient illuminance in lux.</summary>
    public double Lux { get; set; }
    /// <summary>Target brightness in percent.</summary>
    public double Percent { get; set; }
}

internal sealed class TimePoint
{
    /// <summary>Local time of day, "HH:mm".</summary>
    public string Time { get; set; } = "00:00";
    public double Percent { get; set; }
}

internal sealed class WebcamConfig
{
    /// <summary>"Fallback" = only when no ambient light sensor exists, "Always" = also with sensor, "Off".</summary>
    public string Mode { get; set; } = "Fallback";
    /// <summary>Seconds between two camera samples (the camera LED lights up briefly).</summary>
    public int IntervalSeconds { get; set; } = 60;
    /// <summary>
    /// Calibration factor: lux = LuxScale * linearLuma / exposureSeconds.
    /// Without exposure information 1/30 s is assumed. Adjust with the help of "AdaptiveBrightness.exe --probe".
    /// </summary>
    public double LuxScale { get; set; } = 50.0;
    /// <summary>Use the camera exposure time (auto exposure) to estimate brightness. Falls back to pure image brightness.</summary>
    public bool UseExposure { get; set; } = true;
}

internal sealed class AppConfig
{
    /// <summary>Lower limit for the brightness in percent.</summary>
    public int MinBrightness { get; set; } = 10;
    public int MaxBrightness { get; set; } = 100;
    /// <summary>Upper limit while running on battery, 0 = no extra limit.</summary>
    public int BatteryMaxBrightness { get; set; } = 0;

    /// <summary>Control loop interval in seconds.</summary>
    public double TickSeconds { get; set; } = 1.0;
    /// <summary>Maximum change per tick in percentage points (smooth ramp).</summary>
    public int RampStepPercent { get; set; } = 2;
    /// <summary>Only start a change if the target differs by at least this many points.</summary>
    public int HysteresisPercent { get; set; } = 3;
    /// <summary>0..1, weight of the newest lux sample (smoothing in the log domain).</summary>
    public double LuxSmoothing { get; set; } = 0.3;

    /// <summary>If the user changes the brightness manually, adaptive control pauses for this many minutes. 0 = do not detect.</summary>
    public int ManualOverrideMinutes { get; set; } = 10;

    /// <summary>Seconds after which a sensor value is considered outdated.</summary>
    public int SensorTimeoutSeconds { get; set; } = 30;

    /// <summary>Use ambient light sensor and webcam at all (otherwise only the time-of-day curve).</summary>
    public bool UseSensors { get; set; } = true;

    /// <summary>
    /// Where the sensors are read:
    /// "None"   = directly inside the service, no additional process (default, for kiosk devices);
    /// "System" = separate helper process with the SYSTEM token inside the active user session;
    /// "User"   = helper process with the token of the logged-on user.
    /// </summary>
    public string HelperMode { get; set; } = "None";
    public WebcamConfig Webcam { get; set; } = new();

    /// <summary>Lux to brightness curve, interpolated logarithmically.</summary>
    public List<CurvePoint> LuxCurve { get; set; } = new()
    {
        new() { Lux = 0,    Percent = 15 },
        new() { Lux = 10,   Percent = 30 },
        new() { Lux = 50,   Percent = 45 },
        new() { Lux = 200,  Percent = 60 },
        new() { Lux = 500,  Percent = 75 },
        new() { Lux = 1500, Percent = 90 },
        new() { Lux = 5000, Percent = 100 },
    };

    /// <summary>Fallback curve by time of day, interpolated linearly and cyclic over midnight.</summary>
    public List<TimePoint> TimeCurve { get; set; } = new()
    {
        new() { Time = "00:00", Percent = 20 },
        new() { Time = "06:00", Percent = 30 },
        new() { Time = "08:00", Percent = 65 },
        new() { Time = "12:00", Percent = 85 },
        new() { Time = "17:00", Percent = 75 },
        new() { Time = "20:00", Percent = 50 },
        new() { Time = "22:00", Percent = 30 },
    };

    [JsonIgnore] public DateTime LoadedFrom { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Loads the configuration; writes a default file if none exists (only possible for the service/admin).</summary>
    public static AppConfig Load(bool createIfMissing)
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigFile))
            {
                var def = new AppConfig();
                if (createIfMissing)
                {
                    def.Save();
                    def.LoadedFrom = File.GetLastWriteTimeUtc(AppPaths.ConfigFile);
                }
                return def;
            }
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(AppPaths.ConfigFile), Json) ?? new AppConfig();
            cfg.LoadedFrom = File.GetLastWriteTimeUtc(AppPaths.ConfigFile);
            cfg.Normalize();
            return cfg;
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Konfiguration konnte nicht gelesen werden, verwende Standardwerte: {ex.Message}");
            return new AppConfig();
        }
    }

    public void Save()
    {
        EnsureDataDir();
        File.WriteAllText(AppPaths.ConfigFile, JsonSerializer.Serialize(this, Json));
    }

    public static DateTime CurrentFileStamp()
    {
        try { return File.Exists(AppPaths.ConfigFile) ? File.GetLastWriteTimeUtc(AppPaths.ConfigFile) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    private void Normalize()
    {
        MinBrightness = Math.Clamp(MinBrightness, 0, 100);
        MaxBrightness = Math.Clamp(MaxBrightness, MinBrightness, 100);
        BatteryMaxBrightness = Math.Clamp(BatteryMaxBrightness, 0, 100);
        TickSeconds = Math.Clamp(TickSeconds, 0.2, 60);
        RampStepPercent = Math.Clamp(RampStepPercent, 1, 100);
        HysteresisPercent = Math.Clamp(HysteresisPercent, 0, 50);
        LuxSmoothing = Math.Clamp(LuxSmoothing, 0.01, 1.0);
        ManualOverrideMinutes = Math.Clamp(ManualOverrideMinutes, 0, 24 * 60);
        SensorTimeoutSeconds = Math.Clamp(SensorTimeoutSeconds, 5, 3600);
        Webcam.IntervalSeconds = Math.Clamp(Webcam.IntervalSeconds, 5, 3600);
        if (LuxCurve.Count < 2) LuxCurve = new AppConfig().LuxCurve;
        if (TimeCurve.Count < 1) TimeCurve = new AppConfig().TimeCurve;
        LuxCurve = LuxCurve.OrderBy(p => p.Lux).ToList();
    }

    /// <summary>Creates the data directory: SYSTEM/Administrators full control, users read only (config cannot be tampered with).</summary>
    public static void EnsureDataDir()
    {
        if (Directory.Exists(AppPaths.DataDir)) return;
        var di = Directory.CreateDirectory(AppPaths.DataDir);
        try
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ACL konnte nicht gesetzt werden: {ex.Message}");
        }
    }
}
