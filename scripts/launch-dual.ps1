param(
    [int]$Port = 7777,
    [int]$HostSaveSlot = -1,
    [switch]$AutoStart,
    [switch]$QuickStart,
    [switch]$TestCrusade,
    [switch]$PassThru,
    [int]$WindowWidth = 940,
    [int]$WindowHeight = 600,
    [string]$GameExe = "P:\SteamLibrary\steamapps\common\Cult of the Lamb\Cult Of The Lamb.exe",
    [string]$LogDir = (Join-Path $PSScriptRoot "..\logs")
)

if ($TestCrusade) {
    if ($HostSaveSlot -ge 0) { throw "Crusade tests require a temporary cult, not a save slot." }
    $QuickStart = $AutoStart = $true
}
if (-not (Test-Path $GameExe)) {
    Write-Error "Game executable not found at: $GameExe"
    exit 1
}

New-Item -ItemType Directory -Path $LogDir -Force | Out-Null

$hostArgs = @(
    "-noaudio", "--mp-muted",
    "-screen-fullscreen", "0",
    "-screen-width", "$WindowWidth",
    "-screen-height", "$WindowHeight",
    "-logFile", "`"$LogDir\unity-host.log`"",
    "--mp-role=host",
    "--mp-port=$Port",
    "--mp-name=Lamb",
    "--mp-win=10,40,$WindowWidth,$WindowHeight",
    "--mp-logdir=`"$LogDir`""
)
if ($HostSaveSlot -ge 0) {
    $hostArgs += "--mp-save-slot=$HostSaveSlot"
}
if ($AutoStart) {
    $hostArgs += "--mp-auto"
}
if ($QuickStart) {
    $hostArgs += "--mp-quickstart"
}
if ($TestCrusade) {
    $hostArgs += "--mp-test-crusade"
}

$clientX = 20 + $WindowWidth
$clientArgs = @(
    "-noaudio", "--mp-muted",
    "-screen-fullscreen", "0",
    "-screen-width", "$WindowWidth",
    "-screen-height", "$WindowHeight",
    "-logFile", "`"$LogDir\unity-client.log`"",
    "--mp-role=client",
    "--mp-ip=127.0.0.1",
    "--mp-port=$Port",
    "--mp-name=Goat",
    "--mp-no-steam",
    "--mp-win=$clientX,40,$WindowWidth,$WindowHeight",
    "--mp-logdir=`"$LogDir`""
)
if ($AutoStart) {
    $clientArgs += "--mp-auto"
}

Write-Host "Launching Host (Lamb) on left window (UDP :$Port)..." -ForegroundColor Cyan
$hostProc = Start-Process -FilePath $GameExe -ArgumentList $hostArgs -WorkingDirectory (Split-Path $GameExe) -PassThru
if ($PassThru) { $hostProc }

Start-Sleep -Seconds 3

Write-Host "Launching Client (Goat) on right window (--mp-no-steam, joining 127.0.0.1:$Port)..." -ForegroundColor Green
$clientProc = Start-Process -FilePath $GameExe -ArgumentList $clientArgs -WorkingDirectory (Split-Path $GameExe) -PassThru
if ($PassThru) { $clientProc }

Write-Host ""
Write-Host "Host PID:   $($hostProc.Id)"
Write-Host "Client PID: $($clientProc.Id)"
Write-Host "Logs:       $LogDir"
Write-Host "Press F8 inside either window to toggle the Goat over IP panel."
