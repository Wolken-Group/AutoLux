using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;

namespace AdaptiveBrightness;

/// <summary>Installs/removes the Windows service (LocalSystem, automatic start, restart on failure) via sc.exe.</summary>
internal static class ServiceInstaller
{
    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static int Install(bool disableWindowsAdaptive)
    {
        if (!IsAdmin()) return Fail("Für --install sind Administratorrechte nötig.");

        var exe = Environment.ProcessPath!;
        Console.WriteLine($"Installiere Dienst '{AppPaths.ServiceName}' -> {exe}");

        AppConfig.EnsureDataDir();
        if (!File.Exists(AppPaths.ConfigFile)) new AppConfig().Save();

        if (ServiceExists())
        {
            Console.WriteLine("Dienst existiert bereits, wird aktualisiert.");
            Sc("stop", AppPaths.ServiceName);
            WaitStopped();
            Sc("config", AppPaths.ServiceName, "binPath=", $"\"{exe}\"", "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "Adaptive Brightness");
        }
        else if (Sc("create", AppPaths.ServiceName, "binPath=", $"\"{exe}\"", "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "Adaptive Brightness") != 0)
            return Fail("sc create ist fehlgeschlagen.");

        Sc("description", AppPaths.ServiceName, "Regelt die Display-Helligkeit adaptiv (Lichtsensor, Webcam, Tageszeit).");
        Sc("failure", AppPaths.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000");

        if (disableWindowsAdaptive) DisableWindowsAdaptiveBrightness();

        if (Sc("start", AppPaths.ServiceName) != 0) return Fail("Dienst konnte nicht gestartet werden (siehe Ereignisanzeige).");
        Console.WriteLine("Dienst gestartet. Logs: " + AppPaths.LogDir);
        return 0;
    }

    public static int Uninstall()
    {
        if (!IsAdmin()) return Fail("Für --uninstall sind Administratorrechte nötig.");
        if (!ServiceExists()) { Console.WriteLine("Dienst ist nicht installiert."); return 0; }
        Sc("stop", AppPaths.ServiceName);
        WaitStopped();
        var rc = Sc("delete", AppPaths.ServiceName);
        Console.WriteLine(rc == 0 ? "Dienst entfernt. Konfiguration und Logs bleiben in " + AppPaths.DataDir : "sc delete ist fehlgeschlagen.");
        return rc;
    }

    /// <summary>Windows' own adaptive brightness would fight with this service.</summary>
    private static void DisableWindowsAdaptiveBrightness()
    {
        Console.WriteLine("Deaktiviere die Windows-eigene adaptive Helligkeit im aktiven Energiesparplan.");
        Run("powercfg.exe", "/setacvalueindex", "SCHEME_CURRENT", "SUB_VIDEO", "ADAPTBRIGHT", "0");
        Run("powercfg.exe", "/setdcvalueindex", "SCHEME_CURRENT", "SUB_VIDEO", "ADAPTBRIGHT", "0");
        Run("powercfg.exe", "/setactive", "SCHEME_CURRENT");
    }

    private static bool ServiceExists()
        => ServiceController.GetServices().Any(s => string.Equals(s.ServiceName, AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void WaitStopped()
    {
        try
        {
            using var sc = new ServiceController(AppPaths.ServiceName);
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
        }
        catch { /* not running */ }
    }

    private static int Sc(params string[] args) => Run("sc.exe", args);

    private static int Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !string.IsNullOrWhiteSpace(output)) Console.WriteLine(output.Trim());
        return p.ExitCode;
    }

    private static int Fail(string msg)
    {
        Console.Error.WriteLine(msg);
        return 1;
    }
}
