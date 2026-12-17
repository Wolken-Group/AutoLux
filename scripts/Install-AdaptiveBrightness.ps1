<#
.SYNOPSIS
  Installiert den Dienst "AdaptiveBrightness" (LocalSystem) nach %ProgramFiles%\AdaptiveBrightness.
  Geeignet für die Verteilung z. B. über Baramundi (als SYSTEM/Administrator).

.PARAMETER Uninstall
  Entfernt den Dienst und die Programmdatei (Konfiguration/Logs in %ProgramData% bleiben erhalten).

.PARAMETER KeepWindowsAdaptive
  Lässt die Windows-eigene adaptive Helligkeit aktiv (Standard: wird deaktiviert, da sie mit dem Dienst konkurriert).
#>
[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$KeepWindowsAdaptive
)

$ErrorActionPreference = 'Stop'
$target = Join-Path $env:ProgramFiles 'AdaptiveBrightness'
$exeDst = Join-Path $target 'AdaptiveBrightness.exe'
$exeSrc = Join-Path $PSScriptRoot 'AdaptiveBrightness.exe'

if ($Uninstall) {
    if (Test-Path $exeDst) { & $exeDst --uninstall }
    else { sc.exe stop AdaptiveBrightness | Out-Null; sc.exe delete AdaptiveBrightness | Out-Null }
    Start-Sleep -Seconds 2
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Write-Host 'AdaptiveBrightness wurde entfernt.'
    return
}

if (-not (Test-Path $exeSrc)) { throw "AdaptiveBrightness.exe nicht gefunden neben dem Skript: $exeSrc" }

# Bei einem Update zuerst den laufenden Dienst stoppen, damit die Datei ersetzt werden kann.
if (Get-Service -Name AdaptiveBrightness -ErrorAction SilentlyContinue) {
    Stop-Service -Name AdaptiveBrightness -Force -ErrorAction SilentlyContinue
    (Get-Service -Name AdaptiveBrightness).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
}

New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item $exeSrc $exeDst -Force

$arguments = @('--install')
if (-not $KeepWindowsAdaptive) { $arguments += '--disable-windows-adaptive' }
& $exeDst @arguments
if ($LASTEXITCODE -ne 0) { throw "Installation fehlgeschlagen (Exitcode $LASTEXITCODE)." }
