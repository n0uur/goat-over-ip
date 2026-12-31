param(
    [string]$GameDir = "P:\SteamLibrary\steamapps\common\Cult of the Lamb",
    [string]$OutZip = (Join-Path $PSScriptRoot "..\dist\GoatOverIP-v0.2.1-alpha-ForFriend.zip")
)

$ErrorActionPreference = 'Stop'
$staging = Join-Path ([System.IO.Path]::GetTempPath()) "goip-pkg-$(Get-Random)"
New-Item -ItemType Directory -Path $staging -Force | Out-Null
New-Item -ItemType Directory -Path (Split-Path $OutZip) -Force | Out-Null

# Copy BepInEx bootstrap + config (HideManagerGameObject=true) + GoatOverIP plugin DLLs
Copy-Item (Join-Path $GameDir "winhttp.dll") $staging
Copy-Item (Join-Path $GameDir "doorstop_config.ini") $staging

New-Item -ItemType Directory -Path (Join-Path $staging "BepInEx\core") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $staging "BepInEx\config") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $staging "BepInEx\plugins\GoatOverIP") -Force | Out-Null

Copy-Item (Join-Path $GameDir "BepInEx\core\*") (Join-Path $staging "BepInEx\core") -Recurse
Copy-Item (Join-Path $GameDir "BepInEx\config\BepInEx.cfg") (Join-Path $staging "BepInEx\config\BepInEx.cfg")
foreach ($dll in 'GoatOverIP.Plugin.dll', 'GoatOverIP.Core.dll', 'LiteNetLib.dll') {
    Copy-Item (Join-Path $GameDir "BepInEx\plugins\GoatOverIP\$dll") (Join-Path $staging "BepInEx\plugins\GoatOverIP")
}
Copy-Item (Join-Path $PSScriptRoot "..\README.md") (Join-Path $staging "README-GOAT-OVER-IP.md")

if (Test-Path $OutZip) { Remove-Item $OutZip -Force }
Compress-Archive -Path (Join-Path $staging "*") -DestinationPath $OutZip -CompressionLevel Optimal
Remove-Item $staging -Recurse -Force

Write-Host "Packaged ready-to-extract zip for your friend: $OutZip" -ForegroundColor Green
Write-Host "Friend simply extracts the zip directly into their 'Cult of the Lamb' game folder and launches via Steam!" -ForegroundColor Cyan
