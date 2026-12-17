using System.Diagnostics;
using Windows.Devices.Enumeration;
using Windows.Devices.Sensors;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace AdaptiveBrightness;

/// <summary>Ambient light sensor (ALS) of the device through Windows.Devices.Sensors.</summary>
internal sealed class AlsSampler
{
    private readonly LightSensor? _sensor;

    public AlsSampler()
    {
        try
        {
            _sensor = LightSensor.GetDefault();
            if (_sensor != null)
                _sensor.ReportInterval = Math.Max(_sensor.MinimumReportInterval, 1000u);
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Lichtsensor nicht verfügbar: {ex.Message}");
            _sensor = null;
        }
    }

    public bool Present => _sensor != null;

    public double? ReadLux()
    {
        try
        {
            var reading = _sensor?.GetCurrentReading();
            return reading == null ? null : reading.IlluminanceInLux;
        }
        catch (Exception ex)
        {
            FileLog.Debug($"ALS-Lesefehler: {ex.Message}");
            return null;
        }
    }
}

internal readonly record struct WebcamResult(double Lux, double LinearLuma, double? ExposureMs);

/// <summary>
/// Estimates the ambient brightness from the webcam. Shared read-only access (does not disturb video calls),
/// only the average brightness of a few frames is computed; images are neither stored nor transmitted.
/// </summary>
internal static class WebcamSampler
{
    private static readonly double[] SrgbToLinear = BuildLut();

    private static double[] BuildLut()
    {
        var lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            lut[i] = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    public static async Task<bool> IsAvailableAsync()
    {
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            return devices.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<WebcamResult?> CaptureAsync(WebcamConfig cfg)
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync();

        MediaFrameSourceGroup? group = null;
        MediaFrameSourceInfo? info = null;
        foreach (var g in groups)
        {
            foreach (var i in g.SourceInfos)
            {
                if (i.SourceKind != MediaFrameSourceKind.Color) continue;
                bool front = i.DeviceInformation?.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front;
                if (group == null || front)
                {
                    group = g; info = i;
                    if (front) break;
                }
            }
        }
        if (group == null || info == null) return null;

        using var capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            SourceGroup = group,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.Video,
        });

        if (!capture.FrameSources.TryGetValue(info.Id, out var source)) return null;

        using var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

        var sw = Stopwatch.StartNew();
        const int warmupMs = 1500;   // let the auto exposure settle
        var lumas = new List<double>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();

        reader.FrameArrived += (s, _) =>
        {
            try
            {
                using var fr = s.TryAcquireLatestFrame();
                var bmp = fr?.VideoMediaFrame?.SoftwareBitmap;
                if (bmp == null || sw.ElapsedMilliseconds < warmupMs) return;
                double luma = MeanLinearLuma(bmp);
                lock (gate)
                {
                    lumas.Add(luma);
                    if (lumas.Count >= 3) done.TrySetResult(true);
                }
            }
            catch (Exception ex)
            {
                FileLog.Debug($"Frame-Fehler: {ex.Message}");
            }
        };

        var status = await reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
        {
            FileLog.Debug($"Webcam StartAsync: {status}");
            return null;
        }

        await Task.WhenAny(done.Task, Task.Delay(6000));

        double? exposureMs = null;
        if (cfg.UseExposure)
        {
            try
            {
                var ec = capture.VideoDeviceController.ExposureControl;
                if (ec.Supported && ec.Value.TotalMilliseconds > 0) exposureMs = ec.Value.TotalMilliseconds;
            }
            catch { /* not readable in shared mode */ }
        }

        await reader.StopAsync();

        double mean;
        lock (gate)
        {
            if (lumas.Count == 0) return null;
            mean = lumas.Average();
        }

        double expSec = exposureMs.HasValue ? exposureMs.Value / 1000.0 : 1.0 / 30.0;
        double lux = cfg.LuxScale * mean / Math.Max(expSec, 1.0 / 20000.0);
        return new WebcamResult(lux, mean, exposureMs);
    }

    /// <summary>Mean luminance (linear 0..1) of a subsampled frame.</summary>
    private static double MeanLinearLuma(SoftwareBitmap input)
    {
        SoftwareBitmap bmp = input;
        bool converted = false;
        if (bmp.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
        {
            bmp = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            converted = true;
        }
        try
        {
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            var buffer = new Windows.Storage.Streams.Buffer((uint)(w * h * 4));
            bmp.CopyToBuffer(buffer);
            var bytes = new byte[buffer.Length];
            using (var dr = DataReader.FromBuffer(buffer)) dr.ReadBytes(bytes);

            int stride = (int)(buffer.Length / (uint)h);
            double sum = 0; long n = 0;
            for (int y = 0; y < h; y += 8)
            {
                int row = y * stride;
                for (int x = 0; x < w; x += 8)
                {
                    int i = row + x * 4;
                    if (i + 2 >= bytes.Length) continue;
                    double lin = 0.0722 * SrgbToLinear[bytes[i]] + 0.7152 * SrgbToLinear[bytes[i + 1]] + 0.2126 * SrgbToLinear[bytes[i + 2]];
                    sum += lin; n++;
                }
            }
            return n == 0 ? 0 : sum / n;
        }
        finally
        {
            if (converted) bmp.Dispose();
        }
    }
}
