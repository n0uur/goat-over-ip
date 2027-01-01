#!/bin/bash
# Packages Goat over IP with BepInEx for Windows, on a Mac. The mod is the same .NET code on both systems, so it is
# built against the macOS game.
# Usage: scripts/package-windows.sh [game folder]
# The game folder is only read. The result is dist/GoatOverIP-v0.3.0-alpha-ForFriend.zip.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
game_dir="${1:-$HOME/Library/Application Support/Steam/steamapps/common/Cult of the Lamb}"
out_zip="$root/dist/GoatOverIP-v0.3.0-alpha-ForFriend.zip"

bepinex_version="5.4.23.6"
bepinex_zip="BepInEx_win_x64_${bepinex_version}.zip"
bepinex_sha256="6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755"

if [ ! -d "$game_dir/Cult Of The Lamb.app" ]; then
    echo "Cult Of The Lamb.app not found in: $game_dir" >&2
    exit 1
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/goip-win.XXXXXX")"
trap 'rm -rf "$work"' EXIT
stage="$work/stage"
mkdir -p "$stage" "$root/dist"

curl -fsSL -o "$work/$bepinex_zip" \
    "https://github.com/BepInEx/BepInEx/releases/download/v${bepinex_version}/${bepinex_zip}"
echo "$bepinex_sha256  $work/$bepinex_zip" | shasum -a 256 -c -
unzip -q "$work/$bepinex_zip" -d "$stage"

# DeployDir points into the staging folder, so the build never writes to the game folder.
plugin_dir="$stage/BepInEx/plugins/GoatOverIP"
dotnet build "$root/src/GoatOverIP.Plugin/GoatOverIP.Plugin.csproj" -c Release --nologo -v:q -clp:ErrorsOnly \
    "-p:GameDir=$game_dir" \
    "-p:BepInExCoreDir=$stage/BepInEx/core" \
    "-p:DeployDir=$plugin_dir"

mkdir -p "$plugin_dir" "$stage/BepInEx/config"
for dll in GoatOverIP.Plugin.dll GoatOverIP.Core.dll LiteNetLib.dll; do
    cp "$root/src/GoatOverIP.Plugin/bin/Release/netstandard2.1/$dll" "$plugin_dir/"
done
printf '[Chainloader]\n\nHideManagerGameObject = true\n' > "$stage/BepInEx/config/BepInEx.cfg"
cp "$root/README.md" "$stage/README-GOAT-OVER-IP.md"

rm -f "$out_zip"
(cd "$stage" && zip -qr -X "$out_zip" .)
echo "Packaged: $out_zip"
