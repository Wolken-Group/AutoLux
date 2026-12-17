# AutoLux (AdaptiveBrightness)

Copyright © 2026 Phillip Steffenhagen

Windows-Dienst (läuft als **LocalSystem**), der die Helligkeit des Notebook-Displays adaptiv regelt.

Messquellen in dieser Reihenfolge:

1. **Umgebungslichtsensor** (ALS) des Geräts
2. **Webcam** als Ersatz-Lichtsensor (nur wenn kein ALS vorhanden ist, einstellbar)
3. **Tageszeit-Kurve** als letzter Fallback (ohne Sensor, ohne Kamera)

## Funktionsweise

Standard (`HelperMode = "None"`, vorgesehen für **Kiosk-Geräte**): Der Dienst läuft als LocalSystem und liest Lichtsensor und Webcam **selbst** aus, es läuft kein weiterer Prozess und nichts im Benutzerkontext. Die Helligkeit setzt er über WMI (`WmiMonitorBrightnessMethods`).

```
┌───────────────────────────────────────────────┐
│ Dienst (LocalSystem)                          │
│  Lichtsensor ─┐                               │
│  Webcam ──────┼─► Regelschleife ─► WMI-Helligkeit
│  Tageszeit ───┘                               │
└───────────────────────────────────────────────┘
```

Optional kann ein Helfer-Prozess in der Konsolensitzung laufen (`HelperMode = "System"` mit SYSTEM-Token in der Benutzersitzung, oder `"User"` mit dem Token des angemeldeten Benutzers). Er meldet die Messwerte per Named Pipe an den Dienst (Pipe-ACL nur für interaktive Benutzer, der Dienst akzeptiert nur die PID des selbst gestarteten Helfers). Das kann nötig sein, wenn Sensor oder Kamera aus Sitzung 0 heraus nicht ansprechbar sind. Auf Kiosk-Systemen mit gesperrter Prozessausführung (AppLocker o. ä.) bleibt es bei `"None"`.

Regelverhalten:

- Lux-Werte werden im Logarithmus geglättet und über eine einstellbare Kennlinie in Prozent umgerechnet.
- Änderungen erfolgen in kleinen Schritten (sanfte Rampe) und erst ab einer Mindestabweichung (Hysterese).
- **Manuelle Änderung** (Fn-Tasten, Schieberegler) wird erkannt, die Automatik pausiert dann standardmäßig 10 Minuten.
- Optionale Obergrenze im Akkubetrieb.

## Installation

Als Administrator, die EXE und das Skript aus dem Release-ZIP liegen im selben Ordner:

```powershell
.\Install-AdaptiveBrightness.ps1            # kopiert nach C:\Program Files\AdaptiveBrightness, installiert + startet den Dienst
.\Install-AdaptiveBrightness.ps1 -Uninstall # entfernt Dienst und Programmdatei
```

Oder direkt mit der EXE:

```powershell
AdaptiveBrightness.exe --install --disable-windows-adaptive
AdaptiveBrightness.exe --uninstall
```

`--disable-windows-adaptive` schaltet die Windows-eigene adaptive Helligkeit im aktiven Energiesparplan ab (`powercfg ... ADAPTBRIGHT 0`), weil sie sonst gegen den Dienst arbeitet und als manuelle Änderung erkannt würde. Das Skript tut das standardmäßig, außer mit `-KeepWindowsAdaptive`.

## Diagnose

```powershell
AdaptiveBrightness.exe --probe              # normaler Benutzer genügt
AdaptiveBrightness.exe --console --verbose  # Regelung im Vordergrund (Administrator)
psexec -s AdaptiveBrightness.exe --probe    # wie der Dienst (SYSTEM, Sitzung 0), empfohlen für Kiosk-Geräte
```

`--probe` zeigt, ob das Display per WMI steuerbar ist, ob ein Lichtsensor existiert (mit Livewerten), und führt eine Webcam-Messung durch.

Logs: `%ProgramData%\AdaptiveBrightness\logs\service.log` (rollierend, 3 × 1 MB). Logzeilen eines optionalen Helfers erscheinen dort mit dem Präfix `[Helfer]`.

## Konfiguration

`%ProgramData%\AdaptiveBrightness\config.json` wird beim ersten Start mit Standardwerten angelegt. Normale Benutzer haben nur Lesezugriff. Änderungen werden ohne Neustart des Dienstes übernommen.

| Einstellung | Standard | Bedeutung |
|---|---|---|
| `MinBrightness` / `MaxBrightness` | 10 / 100 | Grenzen in Prozent |
| `BatteryMaxBrightness` | 0 | Obergrenze im Akkubetrieb, 0 = aus |
| `RampStepPercent` | 2 | maximale Änderung pro Schritt |
| `HysteresisPercent` | 3 | Mindestabweichung, ab der geregelt wird |
| `LuxSmoothing` | 0.3 | Gewicht des neuesten Messwerts (0..1) |
| `ManualOverrideMinutes` | 10 | Pause nach manueller Änderung, 0 = Erkennung aus |
| `SensorTimeoutSeconds` | 30 | ab wann ein Messwert als veraltet gilt |
| `UseSensors` | true | Lichtsensor/Webcam verwenden (false = nur Tageszeit-Kurve) |
| `HelperMode` | `None` | `None` (im Dienst), `System` oder `User` (Helfer-Prozess, siehe oben) |
| `Webcam.Mode` | `Fallback` | `Fallback` (nur ohne ALS), `Always`, `Off` |
| `Webcam.IntervalSeconds` | 60 | Abstand der Kameramessungen |
| `Webcam.LuxScale` | 50 | Kalibrierfaktor, siehe unten |
| `LuxCurve` | s. Datei | Stützpunkte Lux → Prozent (logarithmisch interpoliert) |
| `TimeCurve` | s. Datei | Stützpunkte Uhrzeit → Prozent (linear, zyklisch über Mitternacht) |

### Webcam

- Zugriff ist *shared read-only*, ein laufender Videoanruf wird nicht gestört. Es wird nur der Helligkeitsmittelwert weniger Bilder berechnet, Bilder werden weder gespeichert noch übertragen.
- Die Kamera-LED leuchtet bei jeder Messung kurz auf (ca. 2 s je `IntervalSeconds`). Für den Dauerbetrieb am Arbeitsplatz ist der ALS oder die Tageszeit-Kurve die bessere Wahl; mit `Webcam.Mode = "Off"` ist die Kamera abgeschaltet.
- Die Lux-Schätzung der Kamera ist grob, weil Webcams ihre Belichtung automatisch regeln. Sie reicht, um dunkle von hellen Räumen zu unterscheiden. Mit `--probe` und einem Luxmeter lässt sich `Webcam.LuxScale` abgleichen.
- Windows muss Desktop-Apps den Kamerazugriff erlauben (Einstellungen → Datenschutz → Kamera, bzw. die zugehörige Richtlinie).

## Grenzen

- Gesteuert wird das **interne Display** (WMI). Externe Monitore (DDC/CI) werden nicht unterstützt.
- Ob Lichtsensor und Webcam aus dem Dienst (Sitzung 0) heraus ansprechbar sind, hängt von Treiber und Windows-Version ab. Mit `psexec -s AdaptiveBrightness.exe --probe` lässt sich das am Zielgerät prüfen. Fehlt der Zugriff, fällt der Dienst automatisch auf die Tageszeit-Kurve zurück, ein Eintrag im Log nennt den Grund.
- Webcam-Zugriff im Dienstkontext ist unter Windows häufig eingeschränkt; der Lichtsensor ist die zuverlässigere Quelle.

## Build

Voraussetzung: .NET 10 SDK.

```powershell
dotnet publish src/AdaptiveBrightness/AdaptiveBrightness.csproj -c Release -r win-x64 -p:PublishSingleFile=true -o publish
```

Jeder Push auf `main` baut den Dienst und veröffentlicht automatisch ein Release (`.github/workflows/release.yml`, Pakete für `win-x64` und `win-arm64`). Der Tag wird dabei selbst gesetzt: `vMAJOR.MINOR.RUN`. `MAJOR.MINOR` stammen aus `<Version>` in `src/AdaptiveBrightness/AdaptiveBrightness.csproj`, `RUN` ist die laufende Nummer des Workflow-Laufs. Ein Release entsteht bei jedem Push, auch wenn nur Dokumentation geändert wurde.

Der Workflow läuft auf GitHub-gehosteten Runnern (`ubuntu-latest` bzw. `windows-latest`). Das ARM64-Paket wird auf dem x64-Windows-Runner als Cross-Build erzeugt.

## Lizenz

Copyright © 2026 Phillip Steffenhagen

Die Software ist **kostenlos nutzbar, auch kommerziell**, darf aber **nicht verkauft** werden. Verbindlich ist der Text in [`LICENSE`](LICENSE). Für enthaltene Bibliotheken (.NET-Laufzeit und NuGet-Pakete) gelten deren eigene Lizenzen.
