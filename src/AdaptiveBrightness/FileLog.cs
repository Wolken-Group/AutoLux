using System.Text;

namespace AdaptiveBrightness;

/// <summary>Simple rolling file log (1 MB, 3 files) in %ProgramData%\AdaptiveBrightness\logs. Thread-safe, never throws.</summary>
internal static class FileLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;
    private const int Keep = 3;

    public static string Prefix { get; set; } = "service";
    public static bool Verbose { get; set; }
    public static bool ToConsole { get; set; }

    /// <summary>If set, lines go here instead of the file (the helper forwards its log lines to the service, because it has no write access to ProgramData).</summary>
    public static Action<string>? Sink { get; set; }

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg) => Write("ERROR", msg);
    public static void Debug(string msg) { if (Verbose) Write("DEBUG", msg); }

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}";
        if (ToConsole) Console.WriteLine(line);
        if (Sink != null)
        {
            try { Sink($"[{level.Trim()}] {msg}"); } catch { }
            return;
        }
        try
        {
            lock (Gate)
            {
                var dir = AppPaths.LogDir;
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, Prefix + ".log");
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes) Rotate(file);
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break the service (e.g. helper without write permission).
        }
    }

    private static void Rotate(string file)
    {
        for (int i = Keep - 1; i >= 1; i--)
        {
            var from = $"{file}.{i}";
            var to = $"{file}.{i + 1}";
            if (File.Exists(to)) File.Delete(to);
            if (File.Exists(from)) File.Move(from, to);
        }
        File.Move(file, file + ".1", true);
    }
}
