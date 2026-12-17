using Microsoft.Extensions.Hosting;

namespace AdaptiveBrightness;

/// <summary>
/// Control loop of the service: pick measurement source (light sensor > webcam > time of day),
/// derive a target brightness, apply it smoothly via WMI, and respect manual changes by the user.
/// </summary>
internal sealed class BrightnessWorker : BackgroundService
{
    private readonly BrightnessController _display = new();
    private readonly SensorHub _hub = new();
    private readonly HelperLauncher _helper = new();

    private AppConfig _cfg = AppConfig.Load(createIfMissing: true);

    private string _source = "";
    private double _smoothLog;          // smoothed log10(lux + 1)
    private bool _smoothInit;
    private long _lastSeq;

    private int? _lastSet;              // value we set last, for manual-override detection
    private bool _ramping;
    private DateTime _pausedUntil = DateTime.MinValue;
    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _nextHelperCheck = DateTime.MinValue;
    private DateTime _nextNoPanelLog = DateTime.MinValue;
    private bool _panelMissingLogged;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        FileLog.Info($"Dienst gestartet (Version {typeof(BrightnessWorker).Assembly.GetName().Version}).");
        FileLog.Info($"Konfiguration: {AppPaths.ConfigFile}");

        FileLog.Info($"Sensor-Modus: {(_cfg.UseSensors ? _cfg.HelperMode : "aus")}");
        _ = Task.Run(() => _hub.RunAsync(ct), CancellationToken.None);

        // HelperMode "None": ambient light sensor / webcam are read directly inside the service (no additional process).
        _ = Task.Run(() => SensorLoop.RunAsync(() => _cfg, () => _cfg.UseSensors && IsMode("None"), _hub.Accept, ct), CancellationToken.None);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { Tick(); }
                catch (Exception ex) { FileLog.Error($"Fehler in der Regelschleife: {ex}"); }

                try { await Task.Delay(TimeSpan.FromSeconds(_cfg.TickSeconds), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            _helper.Stop();
            FileLog.Info("Dienst beendet.");
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _helper.Stop();
        return base.StopAsync(cancellationToken);
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        bool resumed = (now - _lastTick) > TimeSpan.FromSeconds(Math.Max(15, _cfg.TickSeconds * 5)); // standby / time jump
        _lastTick = now;

        ReloadConfigIfChanged();
        SuperviseHelper(now);

        int? current = _display.GetCurrent();
        if (current == null)
        {
            if (!_panelMissingLogged || now >= _nextNoPanelLog)
            {
                FileLog.Warn("Kein per WMI steuerbares Display gefunden (Desktop-PC oder nur externer Monitor?). Versuche es später erneut.");
                _panelMissingLogged = true;
                _nextNoPanelLog = now.AddMinutes(30);
            }
            return;
        }
        _panelMissingLogged = false;

        if (resumed) { _lastSet = null; _ramping = false; }

        // Manual change by the user (Fn keys, slider)? -> pause.
        if (_lastSet != null && _cfg.ManualOverrideMinutes > 0 && Math.Abs(current.Value - _lastSet.Value) > 3)
        {
            _pausedUntil = now.AddMinutes(_cfg.ManualOverrideMinutes);
            _lastSet = null;
            _ramping = false;
            FileLog.Info($"Manuelle Änderung erkannt ({current}%). Automatik pausiert bis {_pausedUntil.ToLocalTime():HH:mm:ss}.");
            return;
        }
        if (now < _pausedUntil) return;

        var (target, desc) = ComputeTarget();
        int max = _cfg.MaxBrightness;
        if (_cfg.BatteryMaxBrightness > 0 && PowerState.OnBattery()) max = Math.Min(max, _cfg.BatteryMaxBrightness);
        target = Math.Clamp(target, _cfg.MinBrightness, Math.Max(_cfg.MinBrightness, max));
        int targetSnapped = _display.Snap((int)Math.Round(target));

        int diff = targetSnapped - current.Value;
        if (diff == 0) { _ramping = false; _lastSet = current; return; }
        if (!_ramping && Math.Abs(diff) < Math.Max(1, _cfg.HysteresisPercent)) return;

        if (!_ramping)
            FileLog.Info($"{desc} -> Ziel {targetSnapped}% (aktuell {current}%)");

        int step = Math.Clamp(diff, -_cfg.RampStepPercent, _cfg.RampStepPercent);
        int next = _display.Snap(current.Value + step);
        if (next == current.Value) next = targetSnapped; // coarse brightness levels
        if (_display.Set(next))
        {
            _lastSet = next;
            _ramping = next != targetSnapped;
        }
    }

    /// <summary>Selects the source and returns the target brightness in percent.</summary>
    private (double percent, string description) ComputeTarget()
    {
        var timeout = TimeSpan.FromSeconds(_cfg.SensorTimeoutSeconds);
        var als = _hub.Als;
        var cam = _hub.Cam;
        var camTimeout = TimeSpan.FromSeconds(Math.Max(_cfg.SensorTimeoutSeconds, _cfg.Webcam.IntervalSeconds * 3));

        string source;
        Sample sample = default;
        if (_cfg.UseSensors && als.IsValid(timeout)) { source = "Lichtsensor"; sample = als; }
        else if (_cfg.UseSensors && !string.Equals(_cfg.Webcam.Mode, "Off", StringComparison.OrdinalIgnoreCase) && cam.IsValid(camTimeout)) { source = "Webcam"; sample = cam; }
        else source = "Tageszeit";

        if (source != _source)
        {
            FileLog.Info($"Messquelle: {source}");
            _source = source;
            _smoothInit = false;
        }

        if (source == "Tageszeit")
            return (Curves.FromTime(_cfg.TimeCurve, DateTime.Now), $"Tageszeit {DateTime.Now:HH:mm}");

        // exponential smoothing in the log domain, one step per new sample
        double x = Math.Log10(sample.Lux + 1);
        if (!_smoothInit) { _smoothLog = x; _smoothInit = true; _lastSeq = sample.Seq; }
        else if (sample.Seq != _lastSeq)
        {
            _smoothLog += _cfg.LuxSmoothing * (x - _smoothLog);
            _lastSeq = sample.Seq;
        }
        double lux = Math.Pow(10, _smoothLog) - 1;
        return (Curves.FromLux(_cfg.LuxCurve, lux), $"{source} {lux:F0} lx");
    }

    private void ReloadConfigIfChanged()
    {
        var stamp = AppConfig.CurrentFileStamp();
        if (stamp != DateTime.MinValue && stamp != _cfg.LoadedFrom)
        {
            _cfg = AppConfig.Load(createIfMissing: false);
            FileLog.Info("Konfiguration neu geladen.");
        }
    }

    private bool IsMode(string mode) => string.Equals(_cfg.HelperMode, mode, StringComparison.OrdinalIgnoreCase)
        || (mode == "None" && !string.Equals(_cfg.HelperMode, "System", StringComparison.OrdinalIgnoreCase) && !string.Equals(_cfg.HelperMode, "User", StringComparison.OrdinalIgnoreCase));

    private void SuperviseHelper(DateTime now)
    {
        if (now < _nextHelperCheck) return;
        _nextHelperCheck = now.AddSeconds(5);

        if (!_cfg.UseSensors || IsMode("None"))
        {
            _helper.Stop();
            _hub.ExpectedClientPid = 0;
            return;
        }
        int before = _helper.Pid;
        int pid = _helper.Ensure(IsMode("User"));
        _hub.ExpectedClientPid = pid;
        if (pid != before) _hub.Reset();
    }
}
