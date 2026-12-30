param(
    [string]$GameDir = 'P:\SteamLibrary\steamapps\common\Cult of the Lamb',
    [int]$TimeoutSeconds = 900,
    [int]$Port = 17471
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$trial = Join-Path $root 'tests\Live'
$run = Join-Path $root ('logs\trial-' + [guid]::NewGuid().ToString('N'))
$plugin = Join-Path $GameDir 'BepInEx\plugins\CoopTrial.dll'
if (Test-Path $plugin) { throw "Refusing to overwrite $plugin" }
if (Get-Process 'Cult Of The Lamb' -ErrorAction SilentlyContinue) { throw 'Exit the game before running the isolated trial.' }
& dotnet build (Join-Path $trial 'CoopTrial.csproj') -c Release "-p:GameDir=$GameDir" --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Could not build the trial.' }
New-Item -ItemType Directory $run | Out-Null
Write-Host "Trial artifacts: $run"
$watcher = [IO.FileSystemWatcher]::new($run, '*.*')
$previous = $env:GOIP_COOP_TRIAL
$instances = @()
try {
    Copy-Item (Join-Path $trial 'bin\Release\netstandard2.1\CoopTrial.dll') $plugin
    $env:GOIP_COOP_TRIAL = $run
    $instances = @(& "$PSScriptRoot\launch-dual.ps1" -GameExe (Join-Path $GameDir 'Cult Of The Lamb.exe') -AutoStart -QuickStart -LogDir $run -Port $Port -PassThru)
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $watcher.EnableRaisingEvents = $true
    while (!(Test-Path "$run\Host.pass") -or !(Test-Path "$run\Client.pass")) {
        foreach ($err in Get-ChildItem "$run\*.error") { throw (Get-Content $err.FullName -Raw) }
        foreach ($game in $instances) { if ($game.HasExited) { throw "Game $($game.Id) exited early" } }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Two-player trial timed out.' }
        $null = $watcher.WaitForChanged([IO.WatcherChangeTypes]::Renamed, 2000)
    }
    foreach ($key in 'newcomers','roster','built','cult','room','initial','quantity','resynced','offers','dialogue','released','closed','opened','relocked','lamb','goat','lambCurse','goatCurse','loadouts','exit','countdown','cancelled','next','difficulty','map','floor','rejoined','boss','reward','home') {
        $a = Get-Content "$run\Host.$key" -Raw
        $b = Get-Content "$run\Client.$key" -Raw
        if ($a -cne $b) { throw "$key differs: $a vs $b" }
        Write-Host "PASS $key = $a"
    }
    foreach ($kind in 'lamb','goat','lambCurse','goatCurse') {
        $picker = if ($kind -like 'lamb*') { 'Host' } else { 'Client' }
        if ((Get-Content "$run\$picker.${kind}Target" -Raw) -ne (Get-Content "$run\Host.$kind" -Raw)) { throw "Equipped the wrong offer: $kind" }
    }
    # Known and harmless: the game's LOD updater runs before UIManager exists, and text fields look for
    # an active controller, which the trial has switched off. The room of the first death has a lamb of its
    # own that outlives the real players by a moment. The game animates on other threads and does not always wait
    # for them before changing an animation; it catches that itself. Anything else fails the trial.
    $known = 'SkeletonAnimationLODGlobalManager|MMInputField\.OnEnable|PlayerFarming\.Update \(\) \[0x00093\]|Spine\.AnimationState\.Apply '
    $exceptions = Select-String -Path "$run\unity-*.log", "$run\goip-*.log" -Pattern 'Exception:|HarmonyException|\[ERROR\]|InvalidProgramException' -Context 0,1
    $errors = @($exceptions | Where-Object { $_.Context.PostContext[0] -notmatch $known })
    if ($exceptions.Count -gt $errors.Count) { Write-Host "Known game exceptions: $($exceptions.Count - $errors.Count)" }
    foreach ($log in Get-ChildItem "$run\goip-*.log") {
        if (!(Select-String -Path $log.FullName -SimpleMatch 'FMOD output: NOSOUND')) { throw "No silent audio confirmation for $log" }
    }
    if ($errors) { throw ($errors | Select-Object -First 5 | Out-String) }
} finally {
    $env:GOIP_COOP_TRIAL = $previous
    $watcher.Dispose()
    foreach ($game in $instances) {
        if (!$game.HasExited) { $null = $game.CloseMainWindow() }
    }
    foreach ($game in $instances) {
        if (!$game.WaitForExit(6000)) { $game.Kill(); $game.WaitForExit() }
    }
    if (Test-Path $plugin) { Remove-Item $plugin }
    Get-ChildItem "$run\goip-*.log" | ForEach-Object { Select-String -Path $_.FullName -Pattern '\[trial\]|\[ERROR\]' | ForEach-Object Line }
}
