using System.IO.Pipes;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AdaptiveBrightness;

/// <summary>Latest measurement of one source.</summary>
internal readonly record struct Sample(double Lux, DateTime Utc, long Seq)
{
    public bool IsValid(TimeSpan maxAge) => Seq > 0 && DateTime.UtcNow - Utc <= maxAge;
}

/// <summary>
/// Pipe server in the service. The helper in the user's session sends line-based messages:
///   ALS &lt;lux&gt;                      sample of the ambient light sensor
///   CAM &lt;lux&gt; &lt;luma&gt; &lt;expMs&gt;     sample of the webcam
///   STATE &lt;als 0|1&gt; &lt;cam 0|1&gt;     which sensors exist
///   LOG &lt;text&gt;                     log line of the helper
/// </summary>
internal sealed class SensorHub
{
    private readonly object _gate = new();
    private Sample _als, _cam;
    private long _seq;

    public bool? AlsPresent { get; private set; }
    public bool? CamPresent { get; private set; }

    /// <summary>PID of the helper started by the service; only this process may send data.</summary>
    public volatile int ExpectedClientPid;

    public Sample Als { get { lock (_gate) return _als; } }
    public Sample Cam { get { lock (_gate) return _cam; } }

    public void Reset()
    {
        lock (_gate)
        {
            _als = default; _cam = default;
            AlsPresent = null; CamPresent = null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateServer();
                await server.WaitForConnectionAsync(ct);

                if (!GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out var pid)
                    || ExpectedClientPid == 0 || pid != (uint)ExpectedClientPid)
                {
                    FileLog.Warn($"Pipe: Verbindung von unerwartetem Prozess {pid} abgelehnt.");
                    continue;
                }

                FileLog.Info($"Sensor-Helfer verbunden (PID {pid}).");
                using var reader = new StreamReader(server);
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) != null)
                    Accept(line);
                FileLog.Info("Sensor-Helfer getrennt.");
                lock (_gate) { _als = default; _cam = default; }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                FileLog.Warn($"Pipe-Fehler: {ex.Message}");
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private static NamedPipeServerStream CreateServer()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        // Only interactively logged-on users may connect; in addition the client PID is checked.
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, sec);
    }

    public void Accept(string line)
    {
        if (line.Length == 0 || line.Length > 512) return;
        var parts = line.Split(' ', 2);
        var arg = parts.Length > 1 ? parts[1] : "";
        switch (parts[0])
        {
            case "ALS":
                if (TryLux(arg.Split(' ')[0], out var als)) lock (_gate) _als = new Sample(als, DateTime.UtcNow, ++_seq);
                break;
            case "CAM":
                if (TryLux(arg.Split(' ')[0], out var cam)) lock (_gate) _cam = new Sample(cam, DateTime.UtcNow, ++_seq);
                FileLog.Debug($"Webcam: {arg}");
                break;
            case "STATE":
                var s = arg.Split(' ');
                if (s.Length >= 2)
                {
                    AlsPresent = s[0] == "1";
                    CamPresent = s[1] == "1";
                    FileLog.Info($"Sensoren: Lichtsensor={(AlsPresent == true ? "ja" : "nein")}, Webcam={(CamPresent == true ? "ja" : "nein")}");
                }
                break;
            case "LOG":
                FileLog.Info("[Helfer] " + arg);
                break;
        }
    }

    private static bool TryLux(string s, out double lux)
    {
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out lux) && double.IsFinite(lux) && lux >= 0 && lux < 1_000_000)
            return true;
        lux = 0;
        return false;
    }
}
