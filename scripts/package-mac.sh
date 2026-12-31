#!/bin/bash
# Builds Goat over IP against the macOS game and packages it with BepInEx for macOS.
# Usage: scripts/package-mac.sh [game folder]
# The game folder is only read. The result is dist/GoatOverIP-v0.2.1-alpha-macOS.zip.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
game_dir="${1:-$HOME/Library/Application Support/Steam/steamapps/common/Cult of the Lamb}"
out_zip="$root/dist/GoatOverIP-v0.2.1-alpha-macOS.zip"

bepinex_version="5.4.23.6"
bepinex_zip="BepInEx_macos_universal_${bepinex_version}.zip"
bepinex_sha256="2e711e21f6570da964fce4654b1976500dbe043f61778bce0008500078564638"

if [ ! -d "$game_dir/Cult Of The Lamb.app" ]; then
    echo "Cult Of The Lamb.app not found in: $game_dir" >&2
    exit 1
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/goip-mac.XXXXXX")"
trap 'rm -rf "$work"' EXIT
stage="$work/stage"
mkdir -p "$stage" "$root/dist"

curl -fsSL -o "$work/$bepinex_zip" \
    "https://github.com/BepInEx/BepInEx/releases/download/v${bepinex_version}/${bepinex_zip}"
echo "$bepinex_sha256  $work/$bepinex_zip" | shasum -a 256 -c -
unzip -q "$work/$bepinex_zip" -d "$stage"
chmod +x "$stage/run_bepinex.sh"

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
