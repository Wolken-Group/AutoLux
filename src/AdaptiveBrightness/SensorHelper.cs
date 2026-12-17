using System.Globalization;
using System.IO.Pipes;

namespace AdaptiveBrightness;

/// <summary>
/// Measurement loop: reads ambient light sensor and webcam and hands lines of the pipe protocol to <c>send</c>.
/// Runs either directly inside the service (HelperMode "None") or in the helper process (pipe as target).
/// </summary>
internal static class SensorLoop
{
    public static async Task RunAsync(Func<AppConfig> getConfig, Func<bool> active, Action<string> send, CancellationToken ct)
    {
        AlsSampler als = new();
        bool camAvailable = false;
        bool announced = false;
        bool lastAls = false, lastCam = false;
        var nextProbe = DateTime.MinValue;
        var nextCam = DateTime.UtcNow;
        var camBackoffUntil = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!active()) { await Task.Delay(5000, ct); continue; }

                var cfg = getConfig();
                var now = DateTime.UtcNow;

                // Sensor service / camera drivers may not be ready right after boot: re-check periodically while something is missing.
                if (now >= nextProbe && (!announced || !als.Present || !camAvailable))
                {
                    nextProbe = now.AddSeconds(60);
                    if (!als.Present) als = new AlsSampler();
                    if (!camAvailable) camAvailable = await WebcamSampler.IsAvailableAsync();
                    if (!announced || als.Present != lastAls || camAvailable != lastCam)
                    {
                        send($"STATE {(als.Present ? 1 : 0)} {(camAvailable ? 1 : 0)}");
                        announced = true; lastAls = als.Present; lastCam = camAvailable;
                    }
                }

                if (als.Present)
                {
                    var lux = als.ReadLux();
                    if (lux != null) send("ALS " + lux.Value.ToString("F1", CultureInfo.InvariantCulture));
                }

                bool wantCam = camAvailable &&
                    (string.Equals(cfg.Webcam.Mode, "Always", StringComparison.OrdinalIgnoreCase) ||
                     (string.Equals(cfg.Webcam.Mode, "Fallback", StringComparison.OrdinalIgnoreCase) && !als.Present));

                if (wantCam && now >= nextCam && now >= camBackoffUntil)
                {
                    nextCam = now.AddSeconds(cfg.Webcam.IntervalSeconds);
                    try
                    {
                        var r = await WebcamSampler.CaptureAsync(cfg.Webcam);
                        if (r != null)
                            send(string.Create(CultureInfo.InvariantCulture, $"CAM {r.Value.Lux:F1} {r.Value.LinearLuma:F4} {r.Value.ExposureMs?.ToString("F2", CultureInfo.InvariantCulture) ?? "-"}"));
                        else
                            camBackoffUntil = now.AddMinutes(5);
                    }
                    catch (IOException) { throw; }
                    catch (Exception ex)
                    {
                        // e.g. no camera access from this session/account, camera in exclusive use, privacy settings
                        FileLog.Warn($"Webcam-Messung fehlgeschlagen: {ex.Message} (nächster Versuch in 5 Minuten)");
                        camBackoffUntil = now.AddMinutes(5);
                    }
                }

                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (IOException) { throw; }
            catch (Exception ex)
            {
                FileLog.Warn($"Sensorschleife: {ex.Message}");
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}

/// <summary>
/// Optional helper process (AdaptiveBrightness.exe --helper) in the session of the logged-on user (HelperMode "System"/"User").
/// Runs the SensorLoop and reports to the service through a named pipe. Exits as soon as the pipe is gone.
/// </summary>
internal static class SensorHelper
{
    public static async Task<int> RunAsync()
    {
        NamedPipeClientStream? pipe = null;
        StreamWriter? writer = null;
        try
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (true)
            {
                pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.Out);
                try { await pipe.ConnectAsync(3000); break; }
                catch (Exception) when (DateTime.UtcNow < deadline) { pipe.Dispose(); await Task.Delay(1000); }
            }
            writer = new StreamWriter(pipe) { AutoFlush = true };
            var w = writer;
            var wGate = new object();
            void Send(string line) { lock (wGate) { w.WriteLine(line); } }

            FileLog.Sink = line => Send("LOG " + line.Replace('\r', ' ').Replace('\n', ' '));
            FileLog.Info($"Helfer läuft als {Environment.UserDomainName}\\{Environment.UserName}");

            var cfg = AppConfig.Load(createIfMissing: false);
            var stamp = AppConfig.CurrentFileStamp();
            AppConfig GetCfg()
            {
                var s = AppConfig.CurrentFileStamp();
                if (s != stamp) { cfg = AppConfig.Load(createIfMissing: false); stamp = s; }
                return cfg;
            }

            using var cts = new CancellationTokenSource();
            var hb = Task.Run(async () =>
            {
                try { while (true) { Send("HB"); await Task.Delay(5000); } }
                catch { cts.Cancel(); }
            });

            await SensorLoop.RunAsync(GetCfg, () => true, Send, cts.Token);
            return 0;
        }
        catch (IOException)
        {
            return 0; // pipe closed: service stopped
        }
        catch (Exception ex)
        {
            FileLog.Error("Helfer beendet sich: " + ex.Message);
            return 1;
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
            pipe?.Dispose();
        }
    }
}

/// <summary>--probe: shows what the current machine offers and how the configuration would behave.</summary>
internal static class Probe
{
    public static async Task<int> RunAsync()
    {
        Console.WriteLine("== AdaptiveBrightness Diagnose ==");
        Console.WriteLine($"Konto: {Environment.UserDomainName}\\{Environment.UserName}, Sitzung {System.Diagnostics.Process.GetCurrentProcess().SessionId}");
        Console.WriteLine("(Auf Kiosk-Geräten sollte --probe wie der Dienst ausgeführt werden: z. B. 'psexec -s AdaptiveBrightness.exe --probe', sonst unterscheidet sich der Gerätezugriff.)");

        var cfg = AppConfig.Load(createIfMissing: false);
        Console.WriteLine($"Konfiguration: {AppPaths.ConfigFile} ({(File.Exists(AppPaths.ConfigFile) ? "vorhanden" : "nicht vorhanden, Standardwerte")})");

        var display = new BrightnessController();
        var cur = display.GetCurrent();
        Console.WriteLine(cur == null
            ? "Display (WMI): nicht steuerbar (Desktop-PC / externer Monitor)"
            : $"Display (WMI): aktuell {cur}%, Stufen: {string.Join(",", display.GetLevels())}");

        Console.WriteLine($"Stromquelle: {(PowerState.OnBattery() ? "Akku" : "Netz")}");
        Console.WriteLine($"Tageszeit-Kurve jetzt ({DateTime.Now:HH:mm}): {Curves.FromTime(cfg.TimeCurve, DateTime.Now):F0}%");

        var als = new AlsSampler();
        Console.WriteLine($"Lichtsensor: {(als.Present ? "vorhanden" : "nicht vorhanden")}");
        if (als.Present)
        {
            for (int i = 0; i < 5; i++)
            {
                var lux = als.ReadLux();
                Console.WriteLine(lux == null
                    ? "  Lux: (kein Wert)"
                    : $"  Lux: {lux.Value:F1}  -> Kennlinie: {Curves.FromLux(cfg.LuxCurve, lux.Value):F0}%");
                await Task.Delay(1000);
            }
        }

        bool cam = await WebcamSampler.IsAvailableAsync();
        Console.WriteLine($"Webcam: {(cam ? "vorhanden" : "nicht vorhanden")}");
        if (cam)
        {
            try
            {
                var r = await WebcamSampler.CaptureAsync(cfg.Webcam);
                Console.WriteLine(r == null
                    ? "  Messung nicht möglich."
                    : $"  lineare Helligkeit {r.Value.LinearLuma:F4}, Belichtung {(r.Value.ExposureMs?.ToString("F2") ?? "unbekannt")} ms -> ca. {r.Value.Lux:F0} lx -> Kennlinie: {Curves.FromLux(cfg.LuxCurve, r.Value.Lux):F0}%");
                Console.WriteLine("  Tipp: Vergleichen Sie den Wert mit einem Luxmeter (oder der Handy-App) und passen Sie Webcam.LuxScale in der config.json an.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  Webcam-Zugriff fehlgeschlagen: {ex.Message}");
                Console.WriteLine("  Prüfen Sie: Einstellungen > Datenschutz > Kamera > 'Desktop-Apps den Zugriff auf Ihre Kamera erlauben'.");
            }
        }
        return 0;
    }
}
