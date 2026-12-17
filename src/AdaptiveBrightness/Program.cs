using AdaptiveBrightness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

const string Usage = """
AdaptiveBrightness - Windows-Dienst (LocalSystem) für adaptive Display-Helligkeit

  AdaptiveBrightness.exe --install [--disable-windows-adaptive]   Dienst installieren und starten (Administrator)
  AdaptiveBrightness.exe --uninstall                              Dienst stoppen und entfernen (Administrator)
  AdaptiveBrightness.exe --probe                                  Diagnose: Display, Lichtsensor, Webcam
  AdaptiveBrightness.exe --console [--verbose]                    Regelung im Vordergrund ausführen (zum Testen, Administrator)

Konfiguration: %ProgramData%\AdaptiveBrightness\config.json   Logs: %ProgramData%\AdaptiveBrightness\logs
""";

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Nur unter Windows lauffähig.");
    return 1;
}

bool Has(string a) => args.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));

if (Has("--helper"))
{
    FileLog.Prefix = "helper";
    return await SensorHelper.RunAsync();
}

if (Has("--probe")) return await Probe.RunAsync();
if (Has("--install")) return ServiceInstaller.Install(Has("--disable-windows-adaptive"));
if (Has("--uninstall")) return ServiceInstaller.Uninstall();

bool asService = WindowsServiceHelpers.IsWindowsService();
bool console = Has("--console");

if (!asService && !console)
{
    Console.WriteLine(Usage);
    return 0;
}

if (console)
{
    FileLog.ToConsole = true;
    FileLog.Verbose = Has("--verbose");
    if (!ServiceInstaller.IsAdmin())
        Console.Error.WriteLine("Hinweis: Ohne Administratorrechte kann die Helligkeit meist nicht gesetzt werden.");
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = AppPaths.ServiceName);
builder.Services.AddHostedService<BrightnessWorker>();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));

await builder.Build().RunAsync();
return 0;
